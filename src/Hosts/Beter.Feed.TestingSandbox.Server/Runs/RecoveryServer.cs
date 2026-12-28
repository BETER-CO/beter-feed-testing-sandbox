#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// Serves a recovery request: it sends the state a playing run keeps of one match to every
/// connection of the run's key that has its snapshot, as RecoverySnapshot, under the gate of
/// the key, so that no message of a run and no connect snapshot goes out between its messages.
/// The request reads the kept state and changes nothing of it.
/// </summary>
internal sealed class RecoveryServer
{
    private readonly TimeProvider _time;
    private readonly RunRegistry _registry;
    private readonly RunGates _gates;
    private readonly IPlaybackSender _sender;
    private readonly RunFaults _connections;

    /// <summary>Initializes a new instance of the <see cref="RecoveryServer"/> class.</summary>
    /// <param name="time">The clock of the run output.</param>
    /// <param name="registry">The runs.</param>
    /// <param name="gates">The gates of the keys.</param>
    /// <param name="sender">Sends to the connections of a key.</param>
    /// <param name="connections">Knows the connections of a key that receive its messages.</param>
    public RecoveryServer(TimeProvider time, RunRegistry registry, RunGates gates, IPlaybackSender sender, RunFaults connections)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _gates = gates ?? throw new ArgumentNullException(nameof(gates));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    /// <summary>Serves one request.</summary>
    /// <param name="apiKey">The key of the request.</param>
    /// <param name="matchId">The match, by the id the run sent it with.</param>
    /// <param name="aborted">
    /// Cancelled when the client of the request leaves; it ends the wait for the gate only,
    /// and a request whose messages have begun to go out is served whole.
    /// </param>
    /// <returns>
    /// True when the messages are sent and on the run output; false when no playing run of the
    /// key holds a State of the match, a run that ended while its messages went out included.
    /// </returns>
    public async Task<bool> ServeAsync(Guid apiKey, Guid matchId, CancellationToken aborted)
    {
        var id = matchId.ToString("D");
        var gate = _gates.Of(apiKey);
        await gate.WaitAsync(aborted);
        try
        {
            // A match id belongs to one run.
            foreach (var run in _registry.List(RunStatus.Playing).Where(run => run.ApiKey == apiKey))
            {
                if (run.Feed?.State.Recovery(id) is { Count: > 0 } messages)
                {
                    return await SendAsync(run, id, messages);
                }
            }

            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> SendAsync(Run run, string matchId, IReadOnlyList<RecoveryMessage> messages)
    {
        // The run can be stopped and deleted while its messages go out: neither takes the gate.
        var stopping = run.Stopping;
        var requestedAt = _time.GetUtcNow();
        run.Output.RecoveryRequested(matchId, requestedAt);
        foreach (var recovery in messages)
        {
            var bound = _connections.BoundOf(run.ApiKey);
            run.Output.Connected(bound, _time.GetUtcNow());
            try
            {
                await _sender.SendAsync(run.ApiKey, recovery.Message, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // The run was stopped while its messages went out: it holds the match no longer.
                return false;
            }

            run.Output.SentInRecovery(_time.GetUtcNow(), bound, recovery);
        }

        return run.RecoveryServed(requestedAt);
    }
}
