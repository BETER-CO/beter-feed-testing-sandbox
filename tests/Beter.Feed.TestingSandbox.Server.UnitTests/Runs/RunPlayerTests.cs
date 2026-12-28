using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.Runs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>The player on a fake clock: due times, stop, failures and directives.</summary>
public sealed class RunPlayerTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly CountingTime _time = new(new DateTimeOffset(2026, 11, 12, 10, 0, 0, TimeSpan.Zero));
    private readonly RecordingSender _sender;
    private readonly RunGates _gates = new();
    private readonly RunFaults _faults;
    private readonly ConcurrentQueue<string> _dropped = new();
    private readonly RunPlayer _player;
    private readonly List<Run> _runs = [];
    private int _timersSeen;

    public RunPlayerTests()
    {
        _sender = new RecordingSender(_time);
        _faults = new RunFaults(_time, connectionId =>
        {
            _dropped.Enqueue(connectionId);
            return Task.CompletedTask;
        });
        _player = new RunPlayer(_time, _sender, new OffsetSequence(), _gates, _faults, NullLogger.Instance);
    }

    public void Dispose()
    {
        foreach (var run in _runs)
        {
            run.Dispose();
        }
    }

    [Fact]
    public async Task Player_SendsEachEntryAtStartedAtPlusAtOverTheAcceleration_InAtOrder_StableForEqualAt()
    {
        var run = NewRun(acceleration: 2, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 3000), Trading(1, 1000), Trading(2, 1000), Trading(3, 0)));

        await _sender.WaitForCountAsync(1);
        _time.Advance(TimeSpan.FromMilliseconds(499));
        await AssertStaysAsync(1);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await _sender.WaitForCountAsync(3);
        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await playback.WaitAsync(Patience);

        int[] order = [3, 1, 2, 0];
        Assert.Equal(order, _sender.Sent.Select(sent => SportId(sent.message)));
        Assert.Equal(new long[] { 0, 500, 500, 1500 }, _sender.Sent.Select(sent => (long)(sent.at - run.CreatedAt).TotalMilliseconds));
        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(run.CreatedAt + TimeSpan.FromMilliseconds(1500), Instant(run, "finishedAt"));
    }

    [Fact]
    public async Task Player_StoppedMidRun_SendsNothingMore()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(Trading(0, 0), Trading(1, 1000), Trading(2, 2000)));
        await _sender.WaitForCountAsync(1);

        Assert.True(run.TryStop(_time.GetUtcNow()));
        await playback.WaitAsync(Patience);
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Single(_sender.Sent);
        Assert.Equal(RunStatus.Stopped, run.Status);
        Assert.False(run.TryComplete(_time.GetUtcNow()));
    }

    [Fact]
    public async Task Player_FailsTheRunOnAnUnsupportedMessageType_NamingTheScriptIndex()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);

        await _player.PlayAsync(run, Script(Trading(0, 0), """{ "at": 0, "channel": "trading", "messageType": "odds", "value": [] }""", Trading(2, 0)))
            .WaitAsync(Patience);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("script entry 1: unsupported messageType 'odds'", run.ToManifest()["error"]!.GetValue<string>());
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Player_FailsTheRunOnACaseFileItCannotRead()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);

        await _player.PlayAsync(run, _ => throw new InvalidDataException("The case file of 1 is not JSON.")).WaitAsync(Patience);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("The case file of 1 is not JSON.", run.ToManifest()["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Player_FiresADirectiveWhenItIsDue_WritesItToTheTimeline_AndSendsTheEntriesAroundIt()
    {
        var run = NewRun(acceleration: 2, start: RunStart.Now);
        Bind("trading-1", run.ApiKey, "trading");
        Bind("incident-1", run.ApiKey, "incident");
        Bind("trading-other", Guid.NewGuid(), "trading");
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 0), """{ "at": 1000, "directive": "connectionDrop", "channels": ["trading", "scoreboard"] }""", Trading(2, 2000)));
        await _sender.WaitForCountAsync(1);

        _time.Advance(TimeSpan.FromMilliseconds(499));
        await AssertStaysAsync(1);
        Assert.Empty(_dropped);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await WaitForAsync(() => !_dropped.IsEmpty);
        _time.Advance(TimeSpan.FromMilliseconds(500));
        await playback.WaitAsync(Patience);

        int[] sent = [0, 2];
        Assert.Equal(sent, _sender.Sent.Select(sent => SportId(sent.message)));
        Assert.Equal(new[] { "trading-1" }, _dropped);
        Assert.Equal(RunStatus.Completed, run.Status);
        var fired = Assert.Single(run.ToManifest()["summary"]!["directives"]!.AsArray())!;
        Assert.Equal(1, fired["scriptIndex"]!.GetValue<int>());
        Assert.Equal("connectionDrop", fired["directive"]!.GetValue<string>());
        Assert.Equal(new[] { "trading", "scoreboard" }, fired["channels"]!.AsArray().Select(channel => channel!.GetValue<string>()));
        Assert.Equal(run.CreatedAt + TimeSpan.FromMilliseconds(500), DateTimeOffset.Parse(fired["at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Player_EndsTheSilenceARunLeftOpen_WhenTheRunIsOver()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);
        Bind("trading-1", run.ApiKey, "trading");
        var playback = _player.PlayAsync(run, Script(
            """{ "at": 0, "directive": "heartbeatStop", "channels": ["trading"] }""", Trading(1, 1000)));
        await WaitForAsync(() => _faults.SilentConnections(HubKind.Trading).Count == 1);

        _time.Advance(TimeSpan.FromMilliseconds(1000));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Empty(_faults.SilentConnections(HubKind.Trading));
    }

    [Fact]
    public async Task Player_OfAnOnConnectRun_FailsWhenNoConnectionJoinsWithinTheWaitTimeout()
    {
        var run = NewRun(acceleration: 20, start: RunStart.OnConnect, waitTimeout: TimeSpan.FromSeconds(5));
        var playback = _player.PlayAsync(run, Script(Trading(0, 0)));

        _time.Advance(TimeSpan.FromMilliseconds(4999));
        await AssertStaysAsync(0);
        Assert.Equal(RunStatus.Waiting, run.Status);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(RunPlayer.NoConnectionJoined, run.ToManifest()["error"]!.GetValue<string>());
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task Player_OfAnOnConnectRun_StartsTheClockWhenAConnectionJoins()
    {
        var run = NewRun(acceleration: 1, start: RunStart.OnConnect, waitTimeout: TimeSpan.FromSeconds(5));
        var playback = _player.PlayAsync(run, Script(Trading(0, 0), Trading(1, 1000)));

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(run.TryStart(_time.GetUtcNow()));
        await _sender.WaitForCountAsync(1);
        _time.Advance(TimeSpan.FromSeconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(new long[] { 2000, 3000 }, _sender.Sent.Select(sent => (long)(sent.at - run.CreatedAt).TotalMilliseconds));
    }

    [Fact]
    public async Task Player_OfAnOnConnectRun_WaitsAWaitTimeoutBeyondTheLongestSingleDelay()
    {
        var run = NewRun(acceleration: 1, start: RunStart.OnConnect, waitTimeout: TimeSpan.FromSeconds(int.MaxValue));
        var playback = _player.PlayAsync(run, Script(Trading(0, 0)));

        _time.Advance(TimeSpan.FromDays(60));
        await AssertStaysAsync(0);
        Assert.Equal(RunStatus.Waiting, run.Status);
        Assert.True(run.TryStart(_time.GetUtcNow()));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Player_SendsAnEntryDueBeyondTheLongestSingleDelay_WhenItIsDue()
    {
        var run = NewRun(acceleration: 0.25, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(Trading(0, 0), Trading(1, 1_500_000_000)));
        await _sender.WaitForCountAsync(1);

        _time.Advance(TimeSpan.FromDays(60));
        await AssertStaysAsync(1);
        Assert.Equal(RunStatus.Playing, run.Status);
        _time.Advance(TimeSpan.FromMilliseconds(6_000_000_000) - TimeSpan.FromDays(60));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(6_000_000_000, (long)(_sender.Sent[1].at - run.CreatedAt).TotalMilliseconds);
    }

    [Fact]
    public async Task Player_AfterAReleaseOfSomeChannelsOfAHold_PlaysOn_AndHoldsTheClockFromTheReleaseOfTheLastUntilEachClosedChannelIsBack()
    {
        const string both = "\"trading\", \"scoreboard\"";
        var run = NewRun(acceleration: 2, start: RunStart.Now);
        Bind("c1", run.ApiKey, "trading");
        Bind("c2", run.ApiKey, "scoreboard");
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 0),
            Fault(Directives.ConnectionHold, 1000, both),
            Fault(Directives.ConnectionRelease, 2000),
            Trading(1, 3000),
            Fault(Directives.ConnectionRelease, 4000, "\"scoreboard\""),
            Trading(2, 5000)));
        await _sender.WaitForCountAsync(1);

        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await WaitForAsync(() => _faults.IsHeld(run.ApiKey, "scoreboard"));
        _faults.Closed("c1");
        _faults.Closed("c2");

        // The release of one channel ends its refusal; the hold is not released and the clock runs.
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await WaitForAsync(() => !_faults.IsHeld(run.ApiKey, "trading"));
        Assert.True(_faults.IsHeld(run.ApiKey, "scoreboard"));
        Assert.Null(Hold(run)["releasedAt"]);
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await _sender.WaitForCountAsync(2);

        // The release of the last channel: the clock waits for both closed channels.
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await WaitForAsync(() => Hold(run)["releasedAt"] is not null);
        Bind("c3", run.ApiKey, "trading");
        await AdvanceAsync(TimeSpan.FromSeconds(7));
        await AssertStaysAsync(2);
        Assert.Null(Hold(run)["returnedAt"]);

        Bind("c4", run.ApiKey, "scoreboard");
        await WaitForAsync(() => Hold(run)["returnedAt"] is not null);
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(new long[] { 0, 1500, 9500 }, _sender.Sent.Select(sent => (long)(sent.at - run.CreatedAt).TotalMilliseconds));
    }

    [Fact]
    public async Task Player_AfterAConnectionRelease_HoldsTheClockUntilTheClosedChannelHasAConnectionAgain_AndEveryLaterEntryIsLaterByTheWait()
    {
        var run = NewRun(acceleration: 2, start: RunStart.Now);
        Bind("c1", run.ApiKey, "trading");
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 0),
            Fault(Directives.ConnectionHold, 1000),
            Trading(1, 2000),
            Fault(Directives.ConnectionRelease, 3000),
            Trading(2, 4000)));
        await _sender.WaitForCountAsync(1);

        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await WaitForAsync(() => _faults.IsHeld(run.ApiKey, "trading"));
        Assert.Equal(new[] { "c1" }, _dropped);
        _faults.Closed("c1");

        // The entry inside the hold is played to no one.
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await _sender.WaitForCountAsync(2);
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await WaitForAsync(() => Hold(run)["releasedAt"] is not null);
        Assert.False(_faults.IsHeld(run.ApiKey, "trading"));

        // The clock stands still: the entry due 500 ms after the release is not sent 7 s after it.
        await AdvanceAsync(TimeSpan.FromSeconds(7));
        await AssertStaysAsync(2);
        Assert.Null(Hold(run)["returnedAt"]);
        Assert.Equal(RunStatus.Playing, run.Status);

        Bind("c2", run.ApiKey, "trading");
        await WaitForAsync(() => Hold(run)["returnedAt"] is not null);
        await AdvanceAsync(TimeSpan.FromMilliseconds(499));
        await AssertStaysAsync(2);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(new long[] { 0, 1000, 9000 }, _sender.Sent.Select(sent => (long)(sent.at - run.CreatedAt).TotalMilliseconds));
        Assert.Equal(
            new long[] { 0, 0, 7000 },
            _sender.Sent.Select(sent => ((Models.TradingInfos.TradingInfoModel[])sent.message.Payload)[0].Timestamp - run.CreatedAt.ToUnixTimeMilliseconds()));
        var hold = Hold(run);
        Assert.Equal(1, hold["scriptIndex"]!.GetValue<int>());
        Assert.Equal(RunOutput.Timestamp(run.CreatedAt + TimeSpan.FromMilliseconds(500)), hold["heldAt"]!.GetValue<string>());
        Assert.Equal(RunOutput.Timestamp(run.CreatedAt + TimeSpan.FromMilliseconds(1500)), hold["releasedAt"]!.GetValue<string>());
        Assert.Equal(RunOutput.Timestamp(run.CreatedAt + TimeSpan.FromMilliseconds(8500)), hold["returnedAt"]!.GetValue<string>());
    }

    [Fact]
    public async Task Player_AfterAConnectionRelease_FailsWhenNoConnectionReturnsWithinTheWaitTimeout()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now, waitTimeout: TimeSpan.FromSeconds(5));
        Bind("c1", run.ApiKey, "trading");
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 0),
            Fault(Directives.ConnectionHold, 1000),
            Fault(Directives.ConnectionRelease, 2000),
            Trading(1, 3000)));
        await _sender.WaitForCountAsync(1);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => _faults.IsHeld(run.ApiKey, "trading"));
        _faults.Closed("c1");
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => Hold(run)["releasedAt"] is not null);

        await AdvanceAsync(TimeSpan.FromMilliseconds(4999));
        await AssertStaysAsync(1);
        Assert.Equal(RunStatus.Playing, run.Status);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(RunPlayer.NoConnectionReturned, run.ToManifest()["error"]!.GetValue<string>());
        Assert.Null(Hold(run)["returnedAt"]);
        Assert.Single(_sender.Sent);
    }

    [Fact]
    public async Task Player_AfterAConnectionRelease_OfAHoldThatClosedNoConnection_WaitsForNone()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 0),
            Fault(Directives.ConnectionHold, 1000),
            Fault(Directives.ConnectionRelease, 2000),
            Trading(1, 3000)));
        await _sender.WaitForCountAsync(1);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => _faults.IsHeld(run.ApiKey, "trading"));
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => Hold(run)["returnedAt"] is not null);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(new long[] { 0, 3000 }, _sender.Sent.Select(sent => (long)(sent.at - run.CreatedAt).TotalMilliseconds));
        Assert.Equal(Hold(run)["releasedAt"]!.GetValue<string>(), Hold(run)["returnedAt"]!.GetValue<string>());
    }

    [Fact]
    public async Task Player_EndsAHoldItsRunLeavesOpen_WithTheRun()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(Trading(0, 0), Fault(Directives.ConnectionHold, 1000), Trading(1, 5000)));
        await _sender.WaitForCountAsync(1);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => _faults.IsHeld(run.ApiKey, "trading"));

        Assert.True(run.TryStop(_time.GetUtcNow()));
        await playback.WaitAsync(Patience);

        Assert.False(_faults.IsHeld(run.ApiKey, "trading"));
        Assert.Null(Hold(run)["releasedAt"]);
    }

    [Fact]
    public async Task Player_InARecoveryWait_HoldsTheClockUntilARequestIsServed_AndEveryLaterEntryIsLaterByTheWait()
    {
        var run = NewRun(acceleration: 2, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(Trading(0, 0), Plain(Directives.RecoveryWait, 1000), Trading(1, 2000)));
        await _sender.WaitForCountAsync(1);
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await WaitForAsync(() => Waits(run).Length == 1);

        // The clock stands still: the entry due 500 ms after the wait is not sent 7 s after it.
        await AdvanceAsync(TimeSpan.FromSeconds(7));
        await AssertStaysAsync(1);
        Assert.Equal(run.CreatedAt + TimeSpan.FromMilliseconds(500), run.OnScriptClock(_time.GetUtcNow()));
        Assert.Null(Waits(run)[0]!["requestedAt"]);
        Assert.Equal(MatchId(_sender.Sent[0].message), Assert.Single(Waits(run)[0]!["matchIds"]!.AsArray())!.GetValue<string>());

        _timersSeen = _time.Timers;
        run.RecoveryServed(_time.GetUtcNow());
        await AdvanceAsync(TimeSpan.FromMilliseconds(499));
        await AssertStaysAsync(1);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Completed, run.Status);
        Assert.Equal(new long[] { 0, 8000 }, _sender.Sent.Select(sent => (long)(sent.at - run.CreatedAt).TotalMilliseconds));
        Assert.Equal(
            new long[] { 0, 7000 },
            _sender.Sent.Select(sent => ((Models.TradingInfos.TradingInfoModel[])sent.message.Payload)[0].Timestamp - run.CreatedAt.ToUnixTimeMilliseconds()));
        var wait = Waits(run)[0]!;
        Assert.Equal(1, wait["scriptIndex"]!.GetValue<int>());
        Assert.Equal(RunOutput.Timestamp(run.CreatedAt + TimeSpan.FromMilliseconds(500)), wait["waitingAt"]!.GetValue<string>());
        Assert.Equal(RunOutput.Timestamp(run.CreatedAt + TimeSpan.FromMilliseconds(7500)), wait["requestedAt"]!.GetValue<string>());
    }

    [Fact]
    public async Task Player_InARecoveryWait_TakesARequestServedEarlier_Once_AndFailsWithoutOneAfterTheWaitTimeout()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now, waitTimeout: TimeSpan.FromSeconds(5));
        var playback = _player.PlayAsync(run, Script(
            Trading(0, 0),
            Plain(Directives.RecoveryWait, 1000),
            Trading(1, 2000),
            Plain(Directives.RecoveryWait, 3000),
            Trading(2, 4000)));
        await _sender.WaitForCountAsync(1);
        run.RecoveryServed(run.CreatedAt);

        // The first wait takes the request made before it: the clock does not stand still.
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await _sender.WaitForCountAsync(2);
        Assert.Equal(RunOutput.Timestamp(run.CreatedAt), Waits(run)[0]!["requestedAt"]!.GetValue<string>());

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => Waits(run).Length == 2);
        await AdvanceAsync(TimeSpan.FromMilliseconds(4999));
        await AssertStaysAsync(2);
        Assert.Equal(RunStatus.Playing, run.Status);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("no recovery request", run.ToManifest()["error"]!.GetValue<string>());
        Assert.Null(Waits(run)[1]!["requestedAt"]);
        Assert.Equal(2, _sender.Sent.Length);
    }

    [Fact]
    public async Task Player_StoppedInARecoveryWait_Ends()
    {
        var run = NewRun(acceleration: 1, start: RunStart.Now);
        var playback = _player.PlayAsync(run, Script(Trading(0, 0), Plain(Directives.RecoveryWait, 0)));
        await WaitForAsync(() => run.ToManifest()["summary"]!["recoveryWaits"] is not null);

        Assert.True(run.TryStop(_time.GetUtcNow()));
        await playback.WaitAsync(Patience);

        Assert.Equal(RunStatus.Stopped, run.Status);
    }

    private static System.Text.Json.Nodes.JsonNode[] Waits(Run run) =>
        run.ToManifest()["summary"]!["recoveryWaits"]?.AsArray().ToArray() ?? [];

    private static string MatchId(PlaybackMessage message) =>
        ((Models.TradingInfos.TradingInfoModel[])message.Payload)[0].Id;

    private static string Plain(string directive, long at) => $$"""{ "at": {{at}}, "directive": "{{directive}}" }""";

    private static System.Text.Json.Nodes.JsonNode Hold(Run run) =>
        run.ToManifest()["summary"]!["connectionHolds"]!.AsArray().Single()!;

    private static string Fault(string directive, long at, string channels = "\"trading\"") =>
        $$"""{ "at": {{at}}, "directive": "{{directive}}", "channels": [{{channels}}] }""";

    private static async Task WaitForAsync(Func<bool> met)
    {
        var watch = Stopwatch.StartNew();
        while (!met())
        {
            Assert.True(watch.Elapsed < Patience, "The condition was not met.");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }

    private static string Trading(int sportId, long at) =>
        $$"""{ "at": {{at}}, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": {{sportId}}, "timestamp": 1720000000000, "msgType": 1 } ] }""";

    private static Func<CancellationToken, Task<CaseScript>> Script(params string[] entries) =>
        _ => Task.FromResult(CaseScript.Parse(JsonDocument.Parse($"{{ \"script\": [ {string.Join(", ", entries)} ] }}")));

    private static int SportId(PlaybackMessage message) =>
        ((Models.TradingInfos.TradingInfoModel[])message.Payload)[0].SportId!.Value;

    private static DateTimeOffset Instant(Run run, string field) =>
        DateTimeOffset.Parse(run.ToManifest()[field]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Advances the clock once the player waits on a timer made since the last such advance.
    /// An advance that came before the player made its timer would leave that timer, which
    /// is counted from the moment it is made, beyond the time the test goes on to.
    /// </summary>
    private async Task AdvanceAsync(TimeSpan by)
    {
        await WaitForAsync(() => _time.Timers > _timersSeen);
        _timersSeen = _time.Timers;
        _time.Advance(by);
    }

    private void Bind(string connectionId, Guid apiKey, string channel)
    {
        _faults.Opened(connectionId, apiKey, channel);
        _faults.Bound(connectionId);
    }

    private Run NewRun(double acceleration, string start, TimeSpan? waitTimeout = null)
    {
        var playedCase = new CaseEntry
        {
            CaseId = 1,
            Summary = new CaseSummary("1.0.0", "baseline", null, [], "Player test.", "Finished", [], 3),
            Content = Encoding.UTF8.GetBytes("{}"),
        };
        var now = _time.GetUtcNow();
        var run = new Run("r-20261112-1000-0001", Guid.NewGuid(), playedCase, acceleration, start, waitTimeout ?? TimeSpan.FromSeconds(60), "3.0.0", now);
        _runs.Add(run);
        if (start == RunStart.Now)
        {
            run.TryStart(now);
        }

        return run;
    }

    /// <summary>
    /// Gives a playback that has nothing due the chance to send anyway, then checks it did
    /// not. The fake clock does not move, so no due time can pass while it waits.
    /// </summary>
    private async Task AssertStaysAsync(int count)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Yield();
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        Assert.Equal(count, _sender.Sent.Length);
    }

    /// <summary>A fake clock that counts the timers made on it.</summary>
    private sealed class CountingTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed class RecordingSender : IPlaybackSender
    {
        private readonly TimeProvider _time;
        private readonly ConcurrentQueue<(DateTimeOffset at, PlaybackMessage message)> _sent = new();

        public RecordingSender(TimeProvider time)
        {
            _time = time;
        }

        public (DateTimeOffset at, PlaybackMessage message)[] Sent => _sent.ToArray();

        public Task SendAsync(Guid apiKey, PlaybackMessage message, CancellationToken cancellationToken)
        {
            _sent.Enqueue((_time.GetUtcNow(), message));
            return Task.CompletedTask;
        }

        public Task SendToConnectionAsync(string connectionId, PlaybackMessage message, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async Task WaitForCountAsync(int count)
        {
            var watch = Stopwatch.StartNew();
            while (_sent.Count < count)
            {
                Assert.True(watch.Elapsed < Patience, $"{_sent.Count} of {count} entries were sent.");
                await Task.Delay(TimeSpan.FromMilliseconds(5));
            }
        }
    }
}
