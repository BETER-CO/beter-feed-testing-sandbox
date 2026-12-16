#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using Beter.Feed.TestingSandbox.Server.Cases;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// Every run the container holds, oldest first, and the open hub connections per key. A
/// connection presenting a key starts the clock of the <c>onConnect</c> runs waiting under
/// it. The host shutting down stops every live run.
/// </summary>
internal sealed class RunRegistry : IHostedService, IDisposable
{
    private readonly object _gate = new();
    private readonly List<Run> _runs = [];
    private readonly HashSet<string> _issued = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> _connections = [];
    private readonly TimeProvider _time;
    private readonly RunPlayer _player;
    private readonly string _sandboxVersion;
    private readonly Func<string, RunOutput> _output;
    private readonly Func<bool> _hostStopping;
    private readonly Func<string, bool> _outputTaken;
    private bool _shuttingDown;

    /// <summary>Initializes a new instance of the <see cref="RunRegistry"/> class.</summary>
    /// <param name="time">The clock of the timestamps.</param>
    /// <param name="player">Plays the runs.</param>
    /// <param name="sandboxVersion">The sandbox version the manifests name.</param>
    /// <param name="output">Opens the output of a run, named by its id; null for outputs that write no file.</param>
    /// <param name="hostStopping">Tells whether the host is shutting down; null for a host that never does.</param>
    /// <param name="outputTaken">
    /// Tells whether an output directory of an earlier container already has a run id, so the
    /// id is not issued again; null for outputs that never outlive the registry.
    /// </param>
    public RunRegistry(
        TimeProvider time,
        RunPlayer player,
        string sandboxVersion,
        Func<string, RunOutput>? output = null,
        Func<bool>? hostStopping = null,
        Func<string, bool>? outputTaken = null)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _sandboxVersion = sandboxVersion;
        _output = output ?? (static _ => new RunOutput(null));
        _hostStopping = hostStopping ?? (static () => false);
        _outputTaken = outputTaken ?? (static _ => false);
    }

    /// <summary>Gets the number of keys with at least one open hub connection.</summary>
    public int ConnectedKeys
    {
        get
        {
            lock (_gate)
            {
                return _connections.Count;
            }
        }
    }

    /// <summary>Creates a run and starts its playback.</summary>
    /// <param name="playedCase">The case, with its case file.</param>
    /// <param name="apiKey">The key that binds the run.</param>
    /// <param name="acceleration">The acceleration.</param>
    /// <param name="start">When the script clock starts, <see cref="RunStart"/>.</param>
    /// <param name="waitTimeout">How long an <c>onConnect</c> run waits for a first connection.</param>
    /// <returns>The run.</returns>
    public Run Create(CaseEntry playedCase, Guid apiKey, double acceleration, string start, TimeSpan waitTimeout)
    {
        Run run;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var runId = NewRunId(now);
            run = new Run(runId, apiKey, playedCase, acceleration, start, waitTimeout, _sandboxVersion, now, _output(runId));
            _runs.Add(run);
            run.WriteManifest();
            if (_shuttingDown)
            {
                // The host is stopping: the run is created stopped and never plays.
                run.TryStop(now);
                return run;
            }

            if (run.Output.Fault is { } fault)
            {
                // No directory to write to: the run fails before it plays anything.
                run.TryFail(now, RunPlayer.OutputNotWritten(fault));
                return run;
            }

            if (start == RunStart.Now || _connections.ContainsKey(apiKey))
            {
                run.TryStart(now);
            }

            run.Playback = Task.Run(() => _player.PlayAsync(run, token => CaseScript.LoadAsync(playedCase, token)));
        }

        return run;
    }

    /// <summary>Lists the runs, oldest first.</summary>
    /// <param name="status">The status a run must have; null for every run.</param>
    /// <returns>The runs.</returns>
    public IReadOnlyList<Run> List(string? status)
    {
        lock (_gate)
        {
            return _runs.Where(run => status is null || run.Status == status).ToArray();
        }
    }

    /// <summary>Finds a run.</summary>
    /// <param name="runId">The run id.</param>
    /// <returns>The run, or null for an unknown id.</returns>
    public Run? Find(string runId)
    {
        lock (_gate)
        {
            return _runs.Find(run => string.Equals(run.RunId, runId, StringComparison.Ordinal));
        }
    }

    /// <summary>Stops a live run.</summary>
    /// <param name="runId">The run id.</param>
    /// <param name="run">The run; null for an unknown id.</param>
    /// <returns><see cref="RunOutcome.Conflict"/> for a run in a terminal status.</returns>
    public RunOutcome Stop(string runId, out Run? run)
    {
        run = Find(runId);
        if (run is null)
        {
            return RunOutcome.NotFound;
        }

        return run.TryStop(_time.GetUtcNow()) ? RunOutcome.Done : RunOutcome.Conflict;
    }

    /// <summary>Removes a run in a terminal status with its output directory; its id then answers as unknown.</summary>
    /// <param name="runId">The run id.</param>
    /// <returns><see cref="RunOutcome.Conflict"/> for a live run.</returns>
    public RunOutcome Delete(string runId) => Delete(runId, out _);

    /// <summary>Removes a run in a terminal status with its output directory; its id then answers as unknown.</summary>
    /// <param name="runId">The run id.</param>
    /// <param name="left">
    /// What the file system answered when part of the directory could not be removed, for
    /// example a file another process holds open; null when the directory is gone. The run is
    /// removed either way.
    /// </param>
    /// <returns><see cref="RunOutcome.Conflict"/> for a live run.</returns>
    public RunOutcome Delete(string runId, out string? left)
    {
        left = null;
        Run? run;
        lock (_gate)
        {
            run = _runs.Find(candidate => string.Equals(candidate.RunId, runId, StringComparison.Ordinal));
            if (run is null)
            {
                return RunOutcome.NotFound;
            }

            if (run.IsLive)
            {
                return RunOutcome.Conflict;
            }

            _runs.Remove(run);
        }

        try
        {
            left = run.Output.Delete();
        }
        finally
        {
            run.Dispose();
        }

        return RunOutcome.Done;
    }

    /// <summary>
    /// A hub connection presenting a key is closed: the timeline of every live run that names
    /// it takes <c>disconnected</c>, by the <c>server</c> for a connection a directive
    /// dropped, by the <c>shutdown</c> while the host stops, otherwise by the <c>client</c>.
    /// </summary>
    /// <param name="connection">The connection as it was when it closed.</param>
    public void ConnectionClosed(RunConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        Run[] runs;
        lock (_gate)
        {
            runs = _runs.Where(run => run.ApiKey == connection.ApiKey).ToArray();
        }

        var by = "client";
        if (connection.Dropped)
        {
            by = "server";
        }
        else if (_hostStopping())
        {
            by = "shutdown";
        }

        var now = _time.GetUtcNow();
        foreach (var run in runs)
        {
            run.Output.Disconnected(connection.ConnectionId, by, now);
        }
    }

    /// <summary>A hub connection presenting a key is open: the waiting <c>onConnect</c> runs under it start.</summary>
    /// <param name="apiKey">The key.</param>
    public void ConnectionJoined(Guid apiKey)
    {
        lock (_gate)
        {
            _connections[apiKey] = _connections.GetValueOrDefault(apiKey) + 1;
            var now = _time.GetUtcNow();
            foreach (var run in _runs.Where(run => run.ApiKey == apiKey && run.Status == RunStatus.Waiting))
            {
                run.TryStart(now);
            }
        }
    }

    /// <summary>
    /// A hub connection presenting a key is about to receive its snapshot: every run of the
    /// key that waits for a first connection starts its script clock.
    /// </summary>
    /// <param name="apiKey">The key.</param>
    /// <returns>The runs of the key that play.</returns>
    public IReadOnlyList<Run> StartWaiting(Guid apiKey)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var runs = _runs.Where(run => run.ApiKey == apiKey).ToArray();
            foreach (var run in runs.Where(run => run.Status == RunStatus.Waiting))
            {
                run.TryStart(now);
            }

            return runs.Where(run => run.Status == RunStatus.Playing).ToArray();
        }
    }

    /// <summary>A hub connection presenting a key is closed.</summary>
    /// <param name="apiKey">The key.</param>
    public void ConnectionLeft(Guid apiKey)
    {
        lock (_gate)
        {
            var open = _connections.GetValueOrDefault(apiKey) - 1;
            if (open > 0)
            {
                _connections[apiKey] = open;
            }
            else
            {
                _connections.Remove(apiKey);
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The number of open hub connections presenting a key.</summary>
    /// <param name="apiKey">The key.</param>
    /// <returns>The count.</returns>
    public int OpenConnections(Guid apiKey)
    {
        lock (_gate)
        {
            return _connections.GetValueOrDefault(apiKey);
        }
    }

    /// <summary>
    /// Ends every <c>waiting</c> or <c>playing</c> run as <c>stopped</c>; a run created
    /// afterwards is created stopped.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the playbacks to halt.</param>
    /// <returns>The stop.</returns>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Run[] live;
        lock (_gate)
        {
            _shuttingDown = true;
            live = _runs.Where(run => run.IsLive).ToArray();
        }

        var now = _time.GetUtcNow();
        foreach (var run in live)
        {
            StopForShutdown(run, now);
        }

        try
        {
            await Task.WhenAll(live.Select(run => run.Playback)).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host does not wait longer; the runs are stopped already.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var run in _runs)
            {
                run.Dispose();
            }

            _runs.Clear();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "One run that cannot be stopped must not keep the others playing.")]
    private static void StopForShutdown(Run run, DateTimeOffset now)
    {
        try
        {
            run.TryStop(now);
        }
        catch (Exception)
        {
            // The run is terminal or disposed already; the next one is stopped regardless.
        }
    }

    /// <summary>A new id, <c>r-yyyyMMdd-HHmm-xxxx</c> in UTC, never issued before in the container.</summary>
    private string NewRunId(DateTimeOffset now)
    {
        string runId;
        do
        {
            runId = string.Create(
                CultureInfo.InvariantCulture,
                $"r-{now.UtcDateTime:yyyyMMdd}-{now.UtcDateTime:HHmm}-{RandomNumberGenerator.GetInt32(0x10000):x4}");
        }
        while (_outputTaken(runId) || !_issued.Add(runId));

        return runId;
    }
}
