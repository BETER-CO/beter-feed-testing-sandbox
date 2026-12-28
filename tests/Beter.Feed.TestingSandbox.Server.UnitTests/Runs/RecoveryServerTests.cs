using System.Collections.Concurrent;
using System.Diagnostics;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.Runs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The serve of a recovery request against what else holds or changes the run at the same
/// moment: a connect snapshot, a connection hold, a stop, a timeout. The clock is a fake one
/// and the sends block where a test says so.
/// </summary>
public sealed class RecoveryServerTests : IDisposable
{
    private const string TimeTableEntry = """{ "at": 0, "channel": "time_table", "messageType": "time_table", "value": [ { "id": "m1", "sportId": 0, "status": 2, "startDate": "2024-07-03T09:46:40Z", "timestamp": 1720000000000, "msgType": 1, "offset": 1 } ] }""";
    private const string TradingEntry = """{ "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 1, "timestamp": 1720000000000, "msgType": 1, "offset": 2 } ] }""";
    private const string LaterEntry = """{ "at": 3000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 2, "timestamp": 1720000003000, "msgType": 1, "offset": 3 } ] }""";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Guid _apiKey = Guid.NewGuid();
    private readonly HookedTime _time = new(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
    private readonly RunGates _gates = new();
    private readonly RunFaults _faults;
    private readonly BlockingSender _sender;
    private readonly RunRegistry _registry;
    private readonly SnapshotServer _snapshots;
    private readonly RecoveryServer _server;

    public RecoveryServerTests()
    {
        var offsets = new OffsetSequence();
        _faults = new RunFaults(_time, connectionId =>
        {
            _faults.Closed(connectionId);
            return Task.CompletedTask;
        });
        _sender = new BlockingSender(_faults);
        _registry = new RunRegistry(_time, new RunPlayer(_time, _sender, offsets, _gates, _faults, NullLogger.Instance), "3.0.0");
        _snapshots = new SnapshotServer(_time, _registry, _gates, _sender, offsets, _faults);
        _server = new RecoveryServer(_time, _registry, _gates, _sender, _faults);
    }

    public void Dispose() => _registry.Dispose();

    [Fact]
    public async Task Request_WhileASnapshotOfTheKeyIsSent_SendsNothingUntilTheSnapshotHasEnded()
    {
        Bind("c1", ChannelNames.Trading);
        var run = Start(TimeTableEntry, TradingEntry, LaterEntry);
        var match = await MatchOfAsync(run);
        _faults.Opened("c2", _apiKey, ChannelNames.Trading);
        var block = _sender.BlockNext(message => message.Method == HubMethods.OnUpdate);
        var snapshot = _snapshots.ServeAsync(
            _apiKey,
            ChannelNames.Trading,
            "c2",
            0,
            _ =>
            {
                _faults.Bound("c2");
                return Task.CompletedTask;
            },
            CancellationToken.None);
        await block.Reached.WaitAsync(Patience);

        // The fake sender completes at once, so a request that did not wait for the gate would have sent its messages here.
        var request = _server.ServeAsync(_apiKey, match, CancellationToken.None);

        Assert.False(request.IsCompleted);
        Assert.DoesNotContain("5", _sender.Received.Select(line => line.Split(' ')[1]));
        block.Release();
        Assert.True(await snapshot.WaitAsync(Patience));
        Assert.True(await request.WaitAsync(Patience));
        Assert.Equal(new[] { "c1 1", "c2 2", "c2 end", "c1 5", "c2 5" }, _sender.Received);
        await _registry.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Request_DuringAConnectionHold_IsServed_SendsNothing_AndIsTakenByALaterRecoveryWait()
    {
        Bind("c1", ChannelNames.Trading);
        var run = Start(
            TimeTableEntry,
            TradingEntry,
            """{ "at": 1000, "directive": "connectionHold", "channels": ["time_table", "trading", "scoreboard", "incident"] }""",
            """{ "at": 2000, "directive": "recoveryWait" }""",
            LaterEntry);
        var match = await MatchOfAsync(run);
        await AdvanceAsync(1, TimeSpan.FromSeconds(1));
        await WaitForAsync(() => _faults.IsHeld(_apiKey, ChannelNames.Trading));
        Assert.Empty(_faults.BoundOf(_apiKey));

        Assert.True(await _server.ServeAsync(_apiKey, match, CancellationToken.None).WaitAsync(Patience));

        Assert.Equal(new[] { "c1 1" }, _sender.Received);
        var requestedAt = RunOutput.Timestamp(_time.GetUtcNow());
        await AdvanceAsync(2, TimeSpan.FromSeconds(1));

        // The wait takes the request at once: the entry after it is due on the script's own time.
        await AdvanceAsync(3, TimeSpan.FromSeconds(1));
        await run.Playback.WaitAsync(Patience);
        Assert.Equal(RunStatus.Completed, run.Status);
        var summary = run.ToManifest()["summary"];
        Assert.Equal(requestedAt, summary["recoveryWaits"]!.AsArray().Single()["requestedAt"].GetValue<string>());
        Assert.Equal(0, summary["snapshots"]["recovery"].GetValue<int>());
        Assert.Equal(new[] { "c1 1" }, _sender.Received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Request_WhoseRunIsStoppedAndDeletedWhileItsMessagesGoOut_IsUnavailable(bool sendIsCancelled)
    {
        Bind("c1", ChannelNames.Timetable);
        var run = Start(TimeTableEntry, TradingEntry, LaterEntry);
        var match = await MatchOfAsync(run);
        var block = _sender.BlockNext(message => MsgTypeOf(message) == "5", sendIsCancelled);
        var request = _server.ServeAsync(_apiKey, match, CancellationToken.None);
        await block.Reached.WaitAsync(Patience);

        Assert.Equal(RunOutcome.Done, _registry.Stop(run.RunId, out _));
        Assert.Equal(RunOutcome.Done, _registry.Delete(run.RunId));
        block.Release();

        Assert.False(await request.WaitAsync(Patience));

        // The gate is free again, but for the playback that takes it to release its script.
        Assert.True(await _gates.Of(_apiKey).WaitAsync(Patience));
    }

    [Fact]
    public async Task Request_AtTheInstantTheRecoveryWaitTimesOut_IsUnavailable_WhenTheRunFails()
    {
        var run = Start(TimeTableEntry, TradingEntry, """{ "at": 0, "directive": "recoveryWait" }""", LaterEntry);
        var match = await MatchOfAsync(run);
        Task<bool> request = null;
        await WaitForAsync(() => _time.Timers == 1);

        // Once the time is up the player reads the clock to end its delay, and again for the
        // instant of the failure: the request arrives between the decision and the failed run.
        _time.AtReading(2, () => request = _server.ServeAsync(_apiKey, match, CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(5));
        await run.Playback.WaitAsync(Patience);

        Assert.NotNull(request);
        Assert.False(await request.WaitAsync(Patience));
        Assert.Equal(RunStatus.Failed, run.Status);
        var manifest = run.ToManifest();
        Assert.Equal(RunPlayer.NoRecoveryRequest, manifest["error"].GetValue<string>());
        Assert.Null(manifest["summary"]["recoveryWaits"].AsArray().Single()["requestedAt"]);
    }

    [Fact]
    public async Task Request_BeingServedWhenTheRecoveryWaitTimesOut_Counts_AndTheRunGoesOn()
    {
        Bind("c1", ChannelNames.Trading);
        var run = Start(TimeTableEntry, TradingEntry, """{ "at": 0, "directive": "recoveryWait" }""", LaterEntry);
        var match = await MatchOfAsync(run);
        await WaitForAsync(() => _time.Timers == 1);
        var block = _sender.BlockNext(message => MsgTypeOf(message) == "5");
        var request = _server.ServeAsync(_apiKey, match, CancellationToken.None);
        await block.Reached.WaitAsync(Patience);

        _time.Advance(TimeSpan.FromSeconds(5));
        block.Release();

        Assert.True(await request.WaitAsync(Patience));
        await AdvanceAsync(2, TimeSpan.FromSeconds(3));
        await run.Playback.WaitAsync(Patience);
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(new[] { "c1 1", "c1 5", "c1 1" }, _sender.Received);
    }

    private static string MsgTypeOf(PlaybackMessage message) =>
        message.Payload is IFeedMessage[] { Length: > 0 } items ? $"{items[0].MsgType}" : "end";

    private static async Task WaitForAsync(Func<bool> met)
    {
        var watch = Stopwatch.StartNew();
        while (!met())
        {
            Assert.True(watch.Elapsed < Patience, "The condition was not met.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }

    /// <summary>Waits until both entries of the match are played, and returns the id the run sent it with.</summary>
    private async Task<Guid> MatchOfAsync(Run run)
    {
        await WaitForAsync(() => _sender.Played.Count >= 2);

        // The gate is free again once the second entry is sent and in the state.
        var gate = _gates.Of(run.ApiKey);
        await gate.WaitAsync();
        gate.Release();
        return Guid.Parse(((IFeedMessage[])_sender.Played.First().Payload)[0].Id);
    }

    /// <summary>Advances the clock once the player has made its nth timer, which counts from the moment it is made.</summary>
    private async Task AdvanceAsync(int timers, TimeSpan by)
    {
        await WaitForAsync(() => _time.Timers >= timers);
        _time.Advance(by);
    }

    private void Bind(string connectionId, string channel)
    {
        _faults.Opened(connectionId, _apiKey, channel);
        _faults.Bound(connectionId);
    }

    private Run Start(params string[] entries) => _registry.Create(
        new CaseEntry
        {
            CaseId = 1,
            Summary = new CaseSummary("1.0.0", "baseline", null, [], "Recovery test.", "Finished", [], 3),
            Content = System.Text.Encoding.UTF8.GetBytes($"{{ \"script\": [ {string.Join(", ", entries)} ] }}"),
        },
        _apiKey,
        acceleration: 1,
        RunStart.Now,
        TimeSpan.FromSeconds(5));

    /// <summary>A fake clock that counts the timers made on it and calls a test at a chosen reading.</summary>
    private sealed class HookedTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;
        private int _readings;
        private Action _hook;

        public int Timers => Volatile.Read(ref _timers);

        public void AtReading(int reading, Action hook)
        {
            _hook = hook;
            Volatile.Write(ref _readings, reading);
        }

        public override DateTimeOffset GetUtcNow()
        {
            if (Volatile.Read(ref _readings) > 0 && Interlocked.Decrement(ref _readings) == 0)
            {
                _hook();
            }

            return base.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    /// <summary>
    /// A sender that delivers to the connections of a key as the hubs do, and holds one
    /// message back until the test releases it.
    /// </summary>
    private sealed class BlockingSender(RunFaults connections) : IPlaybackSender
    {
        private readonly ConcurrentQueue<string> _received = new();
        private Block _block;

        /// <summary>Gets what each connection received, in order: the connection and the <c>msgType</c>, or <c>end</c> for the empty array.</summary>
        public string[] Received => _received.ToArray();

        /// <summary>Gets the messages sent to the connections of a key.</summary>
        public ConcurrentQueue<PlaybackMessage> Played { get; } = new();

        public Block BlockNext(Func<PlaybackMessage, bool> which, bool cancellable = false) => _block = new Block(which, cancellable);

        public async Task SendAsync(Guid apiKey, PlaybackMessage message, CancellationToken cancellationToken)
        {
            await BlockAsync(message, cancellationToken);
            foreach (var connection in connections.BoundOf(apiKey).Where(connection => connection.Channel == message.Channel).OrderBy(connection => connection.ConnectionId))
            {
                _received.Enqueue($"{connection.ConnectionId} {MsgTypeOf(message)}");
            }

            Played.Enqueue(message);
        }

        public async Task SendToConnectionAsync(string connectionId, PlaybackMessage message, CancellationToken cancellationToken)
        {
            await BlockAsync(message, cancellationToken);
            _received.Enqueue($"{connectionId} {MsgTypeOf(message)}");
        }

        private async Task BlockAsync(PlaybackMessage message, CancellationToken cancellationToken)
        {
            if (_block is { } block && block.Which(message))
            {
                _block = null;
                await block.PassAsync();
                if (block.Cancellable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
    }

    /// <summary>One send held back; a cancellable one sees the cancellation once it is released.</summary>
    private sealed class Block(Func<PlaybackMessage, bool> which, bool cancellable)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<PlaybackMessage, bool> Which { get; } = which;

        public bool Cancellable { get; } = cancellable;

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public Task PassAsync()
        {
            _reached.TrySetResult();
            return _released.Task;
        }
    }
}
