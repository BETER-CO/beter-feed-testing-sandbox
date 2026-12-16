#nullable enable

using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Server.Services.Heartbeats;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The faults the directives of the runs produce on the hub connections of their keys: a
/// <c>connectionDrop</c> closes connections from the server side, a <c>heartbeatStop</c>
/// silences <c>OnHeartbeat</c> for a key on the named channels until the run's
/// <c>heartbeatResume</c> or the end of the run. Data is never held back. Every directive
/// that fires is written to the timeline of its run.
/// </summary>
internal sealed class RunFaults : IHeartbeatSilence
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid apiKey, string channel), HashSet<string>> _silences = [];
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
    public void Opened(string connectionId, Guid apiKey, string channel)
    {
        lock (_gate)
        {
            _connections[connectionId] = new Connection(apiKey, channel);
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
            if (_connections.TryGetValue(connectionId, out var connection))
            {
                connection.Bound = true;
            }
        }
    }

    /// <summary>A hub connection is closed.</summary>
    /// <param name="connectionId">The connection.</param>
    public void Closed(string connectionId)
    {
        lock (_gate)
        {
            _connections.Remove(connectionId);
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
    /// its snapshot.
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
            if (!run.TryRecordDirective(directive, _time.GetUtcNow()))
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
                    break;
                case Directives.HeartbeatStop:
                    foreach (var channel in directive.Channels)
                    {
                        if (!_silences.TryGetValue((run.ApiKey, channel), out var runs))
                        {
                            _silences[(run.ApiKey, channel)] = runs = new HashSet<string>(StringComparer.Ordinal);
                        }

                        runs.Add(run.RunId);
                    }

                    break;
                case Directives.HeartbeatResume:
                    foreach (var channel in directive.Channels)
                    {
                        Resume((run.ApiKey, channel), run.RunId);
                    }

                    break;
                default:
                    throw new InvalidOperationException($"No directive '{directive.Directive}'.");
            }
        }

        await Task.WhenAll(dropped.Select(_drop));
        return true;
    }

    /// <summary>
    /// A run is over: every silence it began and did not end is ended. The run is terminal
    /// before this call, so no directive of it fires after it.
    /// </summary>
    /// <param name="run">The run.</param>
    public void Ended(Run run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_gate)
        {
            foreach (var silence in _silences.Keys.Where(silence => silence.apiKey == run.ApiKey).ToArray())
            {
                Resume(silence, run.RunId);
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

    private void Resume((Guid apiKey, string channel) silence, string runId)
    {
        if (_silences.TryGetValue(silence, out var runs) && runs.Remove(runId) && runs.Count == 0)
        {
            _silences.Remove(silence);
        }
    }

    private sealed class Connection
    {
        public Connection(Guid apiKey, string channel)
        {
            ApiKey = apiKey;
            Channel = channel;
        }

        public Guid ApiKey { get; }

        public string Channel { get; }

        public bool Bound { get; set; }
    }
}
