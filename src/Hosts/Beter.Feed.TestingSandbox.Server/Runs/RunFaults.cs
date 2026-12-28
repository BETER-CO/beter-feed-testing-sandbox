#nullable enable

using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Server.Services.Heartbeats;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The faults the directives of the runs produce on the hub connections of their keys: a
/// <c>connectionDrop</c> closes connections from the server side, a <c>heartbeatStop</c>
/// silences <c>OnHeartbeat</c> for a key on the named channels until the run's
/// <c>heartbeatResume</c> or the end of the run, a <c>connectionHold</c> closes the
/// connections of a key on the named channels and has every connect of that key on them
/// refused until the run's <c>connectionRelease</c> or the end of the run. Data is never held
/// back. A <c>retentionEnd</c> and a <c>recoveryWait</c> touch no connection: they act on the
/// state and the clock of the run. Every directive that fires is written to the timeline of its run.
/// </summary>
internal sealed class RunFaults : IHeartbeatSilence
{
    private readonly object _gate = new();
    private readonly Dictionary<string, RunConnection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid apiKey, string channel), HashSet<string>> _silences = [];
    private readonly Dictionary<(Guid apiKey, string channel), HashSet<string>> _holds = [];
    private readonly List<(Guid apiKey, IReadOnlyCollection<string> channels, TaskCompletionSource back)> _returns = [];
    private readonly TimeProvider _time;
    private readonly Func<string, Task> _drop;

    /// <summary>Initializes a new instance of the <see cref="RunFaults"/> class.</summary>
    /// <param name="time">The clock of the timeline.</param>
    /// <param name="drop">Closes a connection, named by its id, from the server side.</param>
    public RunFaults(TimeProvider time, Func<string, Task> drop)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _drop = drop ?? throw new ArgumentNullException(nameof(drop));
    }

    /// <summary>A hub connection presenting a key is open; it has no snapshot yet.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <param name="apiKey">The connection's key.</param>
    /// <param name="channel">The connection's channel.</param>
    /// <param name="protocol">The hub protocol of the connection.</param>
    /// <param name="snapshotBatchSize">The snapshot batch size the connection named; 0 for none.</param>
    /// <returns>
    /// False when a run holds the key away from the channel: the connect was let through
    /// before the hold fired and opens after it. The connection is not kept, and the caller
    /// closes it.
    /// </returns>
    public bool Opened(string connectionId, Guid apiKey, string channel, string protocol = "json", int snapshotBatchSize = 0)
    {
        lock (_gate)
        {
            if (_holds.ContainsKey((apiKey, channel)))
            {
                return false;
            }

            _connections[connectionId] = new RunConnection(connectionId, apiKey, channel, protocol, snapshotBatchSize > 0 ? snapshotBatchSize : null);
            return true;
        }
    }

    /// <summary>Finds an open connection.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <returns>The connection, or null for one that is not open or presents no key.</returns>
    public RunConnection? Find(string connectionId)
    {
        lock (_gate)
        {
            return _connections.GetValueOrDefault(connectionId);
        }
    }

    /// <summary>
    /// The connections of a key that have their snapshot and receive its messages. One a
    /// directive has closed is not among them, also while its close is still under way.
    /// </summary>
    /// <param name="apiKey">The key.</param>
    /// <returns>The connections, on every channel.</returns>
    public IReadOnlyList<RunConnection> BoundOf(Guid apiKey)
    {
        lock (_gate)
        {
            return _connections.Values.Where(connection => connection.Bound && !connection.Dropped && connection.ApiKey == apiKey).ToArray();
        }
    }

    /// <summary>
    /// A connection has its snapshot and receives the messages of its key. The caller holds
    /// the gate of the key, so no directive fires between the snapshot and this call.
    /// </summary>
    /// <param name="connectionId">The connection.</param>
    public void Bound(string connectionId)
    {
        lock (_gate)
        {
            if (!_connections.TryGetValue(connectionId, out var connection))
            {
                return;
            }

            connection.Bound = true;
            foreach (var (apiKey, channels, back) in _returns)
            {
                if (apiKey == connection.ApiKey && IsBack(apiKey, channels))
                {
                    back.TrySetResult();
                }
            }
        }
    }

    /// <summary>Tells whether a run holds the connections of a key away from a channel.</summary>
    /// <param name="apiKey">The key.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>True while a <c>connectionHold</c> of a playing run is not released on the channel.</returns>
    public bool IsHeld(Guid apiKey, string channel)
    {
        lock (_gate)
        {
            return _holds.ContainsKey((apiKey, channel));
        }
    }

    /// <summary>
    /// Waits until every named channel has a connection of a key that has its snapshot, all
    /// at the same moment.
    /// </summary>
    /// <param name="apiKey">The key.</param>
    /// <param name="channels">The channels.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The wait.</returns>
    public async Task ReturnedAsync(Guid apiKey, IReadOnlyCollection<string> channels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var waiting = (apiKey, channels, back: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            if (IsBack(apiKey, channels))
            {
                return;
            }

            _returns.Add(waiting);
        }

        try
        {
            await waiting.back.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            lock (_gate)
            {
                _returns.Remove(waiting);
            }
        }
    }

    /// <summary>A hub connection is closed.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <returns>The connection as it was when it closed, or null for one that was not open.</returns>
    public RunConnection? Closed(string connectionId)
    {
        lock (_gate)
        {
            if (!_connections.Remove(connectionId, out var connection))
            {
                return null;
            }

            connection.Close();
            return connection;
        }
    }

    /// <summary>
    /// Fires one directive of a playing run and writes it to the run's timeline. The caller
    /// holds the gate of the run's key.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="directive">The directive entry.</param>
    /// <param name="connectionId">
    /// The connection whose snapshot batch the directive waited for; null for a directive due
    /// at an offset. A <c>connectionDrop</c> that waited closes this connection only; one due
    /// at an offset closes every connection of the run's key on the named channels that has
    /// its snapshot. A <c>connectionHold</c> closes every connection of the run's key on the
    /// named channels, one still taking its snapshot included.
    /// </param>
    /// <returns>True when the directive fired; false for a run that no longer plays.</returns>
    public async Task<bool> FireAsync(Run run, ScriptEntry directive, string? connectionId = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(directive);
        string[] dropped = [];
        lock (_gate)
        {
            // Under the lock Ended takes: a run that ends while its directive fires either has
            // the silence the directive began ended there, or is found over here.
            var at = _time.GetUtcNow();
            if (!run.TryRecordDirective(directive, at))
            {
                return false;
            }

            switch (directive.Directive)
            {
                case Directives.ConnectionDrop:
                    dropped = connectionId is not null
                        ? [connectionId]
                        : _connections
                            .Where(connection => connection.Value.Bound && connection.Value.ApiKey == run.ApiKey && directive.Channels.Contains(connection.Value.Channel))
                            .Select(connection => connection.Key)
                            .ToArray();
                    foreach (var id in dropped)
                    {
                        if (_connections.TryGetValue(id, out var closing))
                        {
                            closing.Dropped = true;
                        }
                    }

                    break;
                case Directives.HeartbeatStop:
                    foreach (var channel in directive.Channels)
                    {
                        Begin(_silences, (run.ApiKey, channel), run.RunId);
                    }

                    break;
                case Directives.HeartbeatResume:
                    foreach (var channel in directive.Channels)
                    {
                        End(_silences, (run.ApiKey, channel), run.RunId);
                    }

                    break;
                case Directives.ConnectionHold:
                    foreach (var channel in directive.Channels)
                    {
                        Begin(_holds, (run.ApiKey, channel), run.RunId);
                    }

                    // A connection still taking its snapshot is closed too: the hold leaves no connection of the key on the channel.
                    var away = _connections.Values
                        .Where(connection => connection.ApiKey == run.ApiKey && directive.Channels.Contains(connection.Channel))
                        .ToArray();
                    foreach (var connection in away)
                    {
                        connection.Dropped = true;
                    }

                    dropped = away.Select(connection => connection.ConnectionId).ToArray();
                    run.Held(directive, at, away.Select(connection => connection.Channel));
                    break;
                case Directives.ConnectionRelease:
                    // The manifest names the release before a connect is served again.
                    run.Released(directive, at);
                    foreach (var channel in directive.Channels)
                    {
                        End(_holds, (run.ApiKey, channel), run.RunId);
                    }

                    break;
                case Directives.RetentionEnd:
                    StateOf(run).EndRetention();
                    break;
                case Directives.RecoveryWait:
                    run.WaitsForRecovery(directive, at, StateOf(run).MatchIds);
                    break;
                default:
                    throw new InvalidOperationException($"No directive '{directive.Directive}'.");
            }
        }

        await Task.WhenAll(dropped.Select(_drop));
        return true;
    }

    /// <summary>
    /// A run is over: every silence and every hold it began and did not end is ended. The run
    /// is terminal before this call, so no directive of it fires after it.
    /// </summary>
    /// <param name="run">The run.</param>
    public void Ended(Run run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_gate)
        {
            foreach (var silence in _silences.Keys.Where(silence => silence.apiKey == run.ApiKey).ToArray())
            {
                End(_silences, silence, run.RunId);
            }

            foreach (var hold in _holds.Keys.Where(hold => hold.apiKey == run.ApiKey).ToArray())
            {
                End(_holds, hold, run.RunId);
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> SilentConnections(HubKind hub)
    {
        if (RunChannels.Of(hub) is not { } channel)
        {
            return [];
        }

        lock (_gate)
        {
            return _silences.Count == 0
                ? []
                : _connections
                    .Where(connection => connection.Value.Channel == channel && _silences.ContainsKey((connection.Value.ApiKey, channel)))
                    .Select(connection => connection.Key)
                    .ToArray();
        }
    }

    private static RunFeedState StateOf(Run run) =>
        run.Feed?.State ?? throw new InvalidOperationException("The run has no state yet.");

    /// <summary>A run begins a silence or a hold of a key on a channel.</summary>
    private static void Begin(Dictionary<(Guid apiKey, string channel), HashSet<string>> faults, (Guid apiKey, string channel) fault, string runId)
    {
        if (!faults.TryGetValue(fault, out var runs))
        {
            faults[fault] = runs = new HashSet<string>(StringComparer.Ordinal);
        }

        runs.Add(runId);
    }

    /// <summary>A run ends its silence or its hold of a key on a channel; the fault lasts while another run keeps it.</summary>
    private static void End(Dictionary<(Guid apiKey, string channel), HashSet<string>> faults, (Guid apiKey, string channel) fault, string runId)
    {
        if (faults.TryGetValue(fault, out var runs) && runs.Remove(runId) && runs.Count == 0)
        {
            faults.Remove(fault);
        }
    }

    /// <summary>
    /// Tells whether every named channel has a connection of the key with its snapshot. One
    /// a directive has closed does not count, also while its close is still under way. The
    /// caller holds the gate.
    /// </summary>
    private bool IsBack(Guid apiKey, IReadOnlyCollection<string> channels) =>
        channels.All(channel => _connections.Values.Any(connection => connection.Bound && !connection.Dropped && connection.ApiKey == apiKey && connection.Channel == channel));
}
