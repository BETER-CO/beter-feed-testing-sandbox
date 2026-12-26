#nullable enable

using System.Diagnostics.CodeAnalysis;
using Beter.Feed.TestingSandbox.Models;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// Serves the <c>ConnectionSnapshot</c> of a hub connection: the state, at the moment of the
/// connect, of the playing runs of the connection's <c>ApiKey</c> on the connection's channel,
/// in batches of the connection's <c>snapshotBatchSize</c>, ended by the empty array. The
/// connection joins the group of its key under the same gate, so it receives every message
/// sent after its snapshot and none of those the snapshot already holds. A directive of a
/// playing run that waits for a snapshot batch fires here, once per run, on the first
/// connection of one of its channels that is sent that batch.
/// </summary>
internal sealed class SnapshotServer
{
    /// <summary>
    /// How long one connection may take to receive its snapshot. The runs of its key send
    /// nothing meanwhile, so a connection that does not read is given up.
    /// </summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time;
    private readonly RunRegistry _registry;
    private readonly RunGates _gates;
    private readonly IPlaybackSender _sender;
    private readonly OffsetSequence _offsets;
    private readonly RunFaults _faults;

    /// <summary>Initializes a new instance of the <see cref="SnapshotServer"/> class.</summary>
    /// <param name="time">The clock of the connect.</param>
    /// <param name="registry">The runs.</param>
    /// <param name="gates">The gates of the keys.</param>
    /// <param name="sender">Sends to one connection and to the connections of a key.</param>
    /// <param name="offsets">The offset counter of the container.</param>
    /// <param name="faults">Fires the directives that wait for a snapshot batch.</param>
    public SnapshotServer(TimeProvider time, RunRegistry registry, RunGates gates, IPlaybackSender sender, OffsetSequence offsets, RunFaults faults)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _gates = gates ?? throw new ArgumentNullException(nameof(gates));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _offsets = offsets ?? throw new ArgumentNullException(nameof(offsets));
        _faults = faults ?? throw new ArgumentNullException(nameof(faults));
    }

    /// <summary>
    /// Serves the snapshot of one connection and binds the connection to its key. A run of
    /// the key that waits for a first connection starts its script clock here, so this
    /// connection receives the case's <c>initialState</c> as its snapshot.
    /// </summary>
    /// <param name="apiKey">The connection's key.</param>
    /// <param name="channel">The connection's channel.</param>
    /// <param name="connectionId">The connection.</param>
    /// <param name="batchSize">The connection's <c>snapshotBatchSize</c>; 0 when it sets none.</param>
    /// <param name="join">Adds the connection to the group of its key.</param>
    /// <param name="aborted">Cancelled when the connection closes.</param>
    /// <returns>
    /// True when the connection has its snapshot and is bound; false when a <c>connectionDrop</c>
    /// directive that waited for one of its batches closed it, or a directive closed it while
    /// it waited for the gate of its key, and it is not bound.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// The connection closed, or did not take its snapshot within <see cref="Patience"/>. It is not bound.
    /// </exception>
    public async Task<bool> ServeAsync(Guid apiKey, string channel, string connectionId, int batchSize, Func<CancellationToken, Task> join, CancellationToken aborted)
    {
        ArgumentNullException.ThrowIfNull(join);
        using var patience = new CancellationTokenSource(Patience, _time);
        using var served = CancellationTokenSource.CreateLinkedTokenSource(aborted, patience.Token);
        var token = served.Token;
        var gate = _gates.Of(apiKey);
        await gate.WaitAsync(token);
        try
        {
            var items = new List<IFeedMessage>();
            var playing = new List<(Run run, RunFeed feed)>();
            var serving = new List<Served>();
            var owners = new Dictionary<IFeedMessage, Served>(ReferenceEqualityComparer.Instance);
            var connection = _faults.Find(connectionId);
            if (connection is { Dropped: true })
            {
                // A directive closed the connection while it waited for the gate: it is served nothing.
                return false;
            }

            foreach (var run in _registry.StartWaiting(apiKey))
            {
                if (await FeedOfAsync(run, token) is { } feed)
                {
                    var ofRun = new Served(run, feed);
                    serving.Add(ofRun);
                    foreach (var item in feed.State.Snapshot(channel, run.OnScriptClock(_time.GetUtcNow()), run.Acceleration))
                    {
                        items.Add(item);
                        owners.Add(item, ofRun);
                    }

                    playing.Add((run, feed));
                    if (connection is not null)
                    {
                        run.Output.Connected([connection], _time.GetUtcNow());
                    }
                }
            }

            var number = 0;
            foreach (var batch in SnapshotBatches.Of(channel, items, batchSize))
            {
                await _sender.SendToConnectionAsync(connectionId, batch, token);
                number++;
                if (connection is not null)
                {
                    Write(connection, (IFeedMessage[])batch.Payload, owners);
                }

                // The empty array ends the snapshot and is no batch of it.
                if (((Array)batch.Payload).Length > 0 && await FireWaitingAsync(playing, channel, connectionId, number))
                {
                    return false;
                }
            }

            if (connection is not null)
            {
                foreach (var ofRun in serving)
                {
                    ofRun.Run.Output.SnapshotServed(_time.GetUtcNow(), connection, ofRun.Batches, ofRun.Messages);
                }
            }

            await join(token);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Writes one batch a connection was sent to the transcripts of the runs its items belong
    /// to, each item with the script entry whose state it reflects.
    /// </summary>
    private void Write(RunConnection connection, IFeedMessage[] batch, Dictionary<IFeedMessage, Served> owners)
    {
        var now = _time.GetUtcNow();
        foreach (var item in batch)
        {
            var owner = owners[item];
            owner.Run.Output.SentInSnapshot(now, connection, owner.Feed.State.IndexOf(item), item);
            owner.Messages++;
        }

        foreach (var owner in batch.Select(item => owners[item]).Distinct())
        {
            owner.Batches++;
        }
    }

    /// <summary>
    /// Fires the directives of the playing runs that wait for this batch on this channel.
    /// </summary>
    /// <returns>True when one of them closed the connection.</returns>
    private async Task<bool> FireWaitingAsync(List<(Run run, RunFeed feed)> playing, string channel, string connectionId, int batch)
    {
        var dropped = false;
        foreach (var (run, feed) in playing)
        {
            foreach (var directive in feed.Waiting.Where(waiting => waiting.AfterBatch == batch && waiting.Channels.Contains(channel)).ToArray())
            {
                feed.Waiting.Remove(directive);
                dropped |= await _faults.FireAsync(run, directive, connectionId) && directive.Directive == Directives.ConnectionDrop;
            }
        }

        return dropped;
    }

    /// <summary>
    /// The feed of a playing run, made here when the run's own playback has not made it yet.
    /// Null for a run that ended meanwhile or whose case cannot be played.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The playback of the run meets the same defect and ends the run failed; the connection is served regardless.")]
    private async Task<RunFeed?> FeedOfAsync(Run run, CancellationToken served)
    {
        if (run.Feed is { } feed)
        {
            return feed;
        }

        try
        {
            using var waited = CancellationTokenSource.CreateLinkedTokenSource(run.Stopping, served);
            var reading = await run.Script.WaitAsync(waited.Token);
            var script = await reading.WaitAsync(waited.Token);
            return run.Status == RunStatus.Playing
                ? await RunFeed.OfAsync(run, script, _offsets, _sender, _faults, _time, run.Stopping)
                : null;
        }
        catch (Exception) when (!served.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>What one snapshot carries of one run.</summary>
    private sealed class Served
    {
        public Served(Run run, RunFeed feed)
        {
            Run = run;
            Feed = feed;
        }

        public Run Run { get; }

        public RunFeed Feed { get; }

        public int Batches { get; set; }

        public int Messages { get; set; }
    }
}
