#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// What one run has sent so far, as its connections must see it: the rewrite of the run and
/// the state of its matches. It exists from the moment the script clock has started and the
/// script is read; it is made, read and changed under the gate of the run's key only.
/// </summary>
internal sealed class RunFeed
{
    private RunFeed(PlaybackRewriter rewriter, IEnumerable<ScriptEntry> waiting)
    {
        Rewriter = rewriter;
        Waiting = [.. waiting];
    }

    /// <summary>Gets the rewrite of the run.</summary>
    public PlaybackRewriter Rewriter { get; }

    /// <summary>Gets the state of the run's matches per channel.</summary>
    public RunFeedState State { get; } = new();

    /// <summary>
    /// Gets the directives of the run that wait for a snapshot batch and have not fired. One
    /// that fires is taken off, so it fires once per run.
    /// </summary>
    public List<ScriptEntry> Waiting { get; }

    /// <summary>
    /// The feed of a run, made on the first call: the case's <c>initialState</c> becomes the
    /// state of the run and goes to the connections open at that moment as
    /// <c>BookingSnapshot</c>, each item on the transcript. The run has its feed only once every item is sent; a call that
    /// fails leaves the run without one. The caller holds the gate of the run's key.
    /// </summary>
    /// <param name="run">The run; its script clock has started.</param>
    /// <param name="script">The run's script.</param>
    /// <param name="offsets">The offset counter of the container.</param>
    /// <param name="sender">Sends to the connections of the run's key.</param>
    /// <param name="connections">Knows the connections of the run's key that receive its messages.</param>
    /// <param name="time">The clock of the transcript.</param>
    /// <param name="cancellationToken">Cancels the sends.</param>
    /// <returns>The feed.</returns>
    /// <exception cref="InvalidDataException">The <c>initialState</c> cannot be played; nothing was sent.</exception>
    public static async Task<RunFeed> OfAsync(Run run, CaseScript script, OffsetSequence offsets, IPlaybackSender sender, RunFaults connections, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(sender);
        if (run.Feed is { } made)
        {
            return made;
        }

        var startedAt = run.StartedAt ?? throw new InvalidOperationException("The script clock has not started.");
        var feed = new RunFeed(new PlaybackRewriter(startedAt, run.Acceleration, offsets, script.Bases), script.Waiting);
        var initial = script.InitialState.Select(feed.Rewriter.RewriteInitial).ToArray();
        foreach (var message in initial)
        {
            feed.State.Apply(message);
            run.Output.Played(message);
        }

        // The connections open before the run began are bound to it from here.
        foreach (var message in initial)
        {
            var bound = connections.BoundOf(run.ApiKey);
            run.Output.Connected(bound, time.GetUtcNow());
            await sender.SendAsync(run.ApiKey, message, cancellationToken);
            run.Output.Sent(time.GetUtcNow(), bound, null, message);
        }

        run.Output.Connected(connections.BoundOf(run.ApiKey), time.GetUtcNow());

        run.Feed = feed;
        return feed;
    }
}
