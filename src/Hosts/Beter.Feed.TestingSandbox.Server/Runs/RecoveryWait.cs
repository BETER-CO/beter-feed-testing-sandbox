#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// One <c>recoveryWait</c> a run fired, as <c>summary.recoveryWaits</c> of the manifest lists
/// it. It is read and changed under the gate of its run only, but for <see cref="Served"/>.
/// </summary>
internal sealed class RecoveryWait
{
    private readonly TaskCompletionSource _served = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Initializes a new instance of the <see cref="RecoveryWait"/> class.</summary>
    /// <param name="scriptIndex">The script index of the directive.</param>
    /// <param name="matchIds">The matches the state of the run held when the directive fired.</param>
    /// <param name="waitingAt">The instant the directive fired.</param>
    public RecoveryWait(int scriptIndex, IReadOnlyList<string> matchIds, DateTimeOffset waitingAt)
    {
        ScriptIndex = scriptIndex;
        MatchIds = matchIds;
        WaitingAt = waitingAt;
    }

    /// <summary>Gets the script index of the directive.</summary>
    public int ScriptIndex { get; }

    /// <summary>Gets the ids, as sent, of the matches the state of the run held when the directive fired.</summary>
    public IReadOnlyList<string> MatchIds { get; }

    /// <summary>Gets the instant the directive fired.</summary>
    public DateTimeOffset WaitingAt { get; }

    /// <summary>Gets the instant of the recovery request the wait took; null until it has one.</summary>
    public DateTimeOffset? RequestedAt { get; private set; }

    /// <summary>Gets the task that completes when the wait has its request.</summary>
    public Task Served => _served.Task;

    /// <summary>Gives the wait its request, whose messages are sent.</summary>
    /// <param name="requestedAt">The instant of the request.</param>
    public void Take(DateTimeOffset requestedAt)
    {
        RequestedAt = requestedAt;
        _served.TrySetResult();
    }
}
