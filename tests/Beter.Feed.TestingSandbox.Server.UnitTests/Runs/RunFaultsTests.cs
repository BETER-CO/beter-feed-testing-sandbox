using System.Text;
using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.Runs;
using Microsoft.Extensions.Time.Testing;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>What a directive does to the connections of its run's key, and to no other.</summary>
public sealed class RunFaultsTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
    private readonly List<string> _dropped = [];
    private readonly List<Run> _runs = [];
    private readonly RunFaults _faults;

    public RunFaultsTests()
    {
        _faults = new RunFaults(_time, connectionId =>
        {
            _dropped.Add(connectionId);
            return Task.CompletedTask;
        });
    }

    public void Dispose()
    {
        foreach (var run in _runs)
        {
            run.Dispose();
        }
    }

    [Fact]
    public async Task HeartbeatStop_SilencesTheNamedChannelsOfTheRunsKey_UntilTheResumeOfTheSameRun()
    {
        var run = NewRun(Guid.NewGuid());
        Open("trading-1", run.ApiKey, "trading");
        Open("incident-1", run.ApiKey, "incident");
        Open("scoreboard-1", run.ApiKey, "scoreboard");
        Open("trading-other", Guid.NewGuid(), "trading");

        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.HeartbeatStop, "trading", "incident")));

        Assert.Equal(new[] { "trading-1" }, _faults.SilentConnections(HubKind.Trading));
        Assert.Equal(new[] { "incident-1" }, _faults.SilentConnections(HubKind.Incident));
        Assert.Empty(_faults.SilentConnections(HubKind.Scoreboard));
        Assert.Empty(_faults.SilentConnections(HubKind.TimeTable));

        // A connection that opens during the silence is silent from its first moment.
        _faults.Opened("trading-2", run.ApiKey, "trading");
        Assert.Equal(new[] { "trading-1", "trading-2" }, _faults.SilentConnections(HubKind.Trading).Order());

        Assert.True(await _faults.FireAsync(run, Directive(1, Directives.HeartbeatResume, "trading")));

        Assert.Empty(_faults.SilentConnections(HubKind.Trading));
        Assert.Equal(new[] { "incident-1" }, _faults.SilentConnections(HubKind.Incident));
        Assert.Empty(_dropped);
    }

    [Fact]
    public async Task Silence_OfAKeyWithTwoRuns_LastsUntilEachRunHasResumedOrEnded()
    {
        var apiKey = Guid.NewGuid();
        var (first, second) = (NewRun(apiKey, "r-1"), NewRun(apiKey, "r-2"));
        Open("trading-1", apiKey, "trading");
        await _faults.FireAsync(first, Directive(0, Directives.HeartbeatStop, "trading"));
        await _faults.FireAsync(second, Directive(0, Directives.HeartbeatStop, "trading"));

        await _faults.FireAsync(first, Directive(1, Directives.HeartbeatResume, "trading"));
        Assert.Single(_faults.SilentConnections(HubKind.Trading));

        _faults.Ended(second);
        Assert.Empty(_faults.SilentConnections(HubKind.Trading));
    }

    [Fact]
    public async Task ConnectionDrop_DueAtAnOffset_ClosesTheBoundConnectionsOfTheKeyOnTheNamedChannels()
    {
        var run = NewRun(Guid.NewGuid());
        Open("trading-1", run.ApiKey, "trading");
        Open("trading-2", run.ApiKey, "trading");
        Open("incident-1", run.ApiKey, "incident");
        Open("trading-other", Guid.NewGuid(), "trading");
        _faults.Opened("trading-unserved", run.ApiKey, "trading");
        _faults.Closed("trading-2");

        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.ConnectionDrop, "trading", "scoreboard")));

        Assert.Equal(new[] { "trading-1" }, _dropped);
    }

    [Fact]
    public async Task ConnectionDrop_ThatWaitedForABatch_ClosesTheConnectionOfThatBatchOnly()
    {
        var run = NewRun(Guid.NewGuid());
        Open("trading-1", run.ApiKey, "trading");
        _faults.Opened("trading-2", run.ApiKey, "trading");

        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.ConnectionDrop, "trading") with { AfterBatch = 2 }, "trading-2"));

        Assert.Equal(new[] { "trading-2" }, _dropped);
    }

    [Fact]
    public async Task ConnectionHold_ClosesEveryConnectionOfTheKeyOnTheNamedChannels_AndHoldsTheKeyAwayFromThem_UntilTheReleaseOfTheSameRun()
    {
        var run = NewRun(Guid.NewGuid());
        var other = Guid.NewGuid();
        Open("trading-1", run.ApiKey, "trading");
        Open("incident-1", run.ApiKey, "incident");
        Open("trading-other", other, "trading");
        _faults.Opened("trading-unserved", run.ApiKey, "trading");

        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.ConnectionHold, "trading", "scoreboard")));

        // A connection still taking its snapshot is closed too.
        Assert.Equal(new[] { "trading-1", "trading-unserved" }, _dropped.Order());
        Assert.True(_faults.IsHeld(run.ApiKey, "trading"));
        Assert.True(_faults.IsHeld(run.ApiKey, "scoreboard"));
        Assert.False(_faults.IsHeld(run.ApiKey, "incident"));
        Assert.False(_faults.IsHeld(other, "trading"));
        var held = Assert.Single(run.ToManifest()["summary"]!["connectionHolds"]!.AsArray())!;
        Assert.Equal(0, held["scriptIndex"]!.GetValue<int>());
        Assert.Equal(new[] { "trading", "scoreboard" }, held["channels"]!.AsArray().Select(channel => channel!.GetValue<string>()));
        Assert.Equal(RunOutput.Timestamp(_time.GetUtcNow()), held["heldAt"]!.GetValue<string>());
        Assert.Null(held["releasedAt"]);
        Assert.Null(held["returnedAt"]);

        // A release of one channel leaves the hold open on the other.
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await _faults.FireAsync(run, Directive(1, Directives.ConnectionRelease, "scoreboard")));
        Assert.True(_faults.IsHeld(run.ApiKey, "trading"));
        Assert.False(_faults.IsHeld(run.ApiKey, "scoreboard"));
        Assert.Null(run.ToManifest()["summary"]!["connectionHolds"]![0]!["releasedAt"]);
        Assert.Empty(run.AwaitedChannels());

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await _faults.FireAsync(run, Directive(2, Directives.ConnectionRelease, "trading")));
        Assert.False(_faults.IsHeld(run.ApiKey, "trading"));
        held = run.ToManifest()["summary"]!["connectionHolds"]![0]!;
        Assert.Equal(RunOutput.Timestamp(_time.GetUtcNow()), held["releasedAt"]!.GetValue<string>());
        Assert.Null(held["returnedAt"]);

        // The clock waits on the channel the hold closed a connection on, not on the one it found empty.
        Assert.Equal(new[] { "trading" }, run.AwaitedChannels());
        _time.Advance(TimeSpan.FromSeconds(1));
        run.Returned(_time.GetUtcNow());
        Assert.Empty(run.AwaitedChannels());
        Assert.Equal(RunOutput.Timestamp(_time.GetUtcNow()), run.ToManifest()["summary"]!["connectionHolds"]![0]!["returnedAt"]!.GetValue<string>());
    }

    [Fact]
    public async Task Hold_OfAKeyWithTwoRuns_LastsUntilEachRunHasReleasedOrEnded()
    {
        var apiKey = Guid.NewGuid();
        var (first, second) = (NewRun(apiKey, "r-1"), NewRun(apiKey, "r-2"));
        await _faults.FireAsync(first, Directive(0, Directives.ConnectionHold, "trading"));
        await _faults.FireAsync(second, Directive(0, Directives.ConnectionHold, "trading"));

        await _faults.FireAsync(first, Directive(1, Directives.ConnectionRelease, "trading"));
        Assert.True(_faults.IsHeld(apiKey, "trading"));

        // A hold its run leaves open ends with the run.
        _faults.Ended(second);
        Assert.False(_faults.IsHeld(apiKey, "trading"));
    }

    [Fact]
    public async Task ReturnedAsync_CompletesOnceEveryNamedChannelHasAConnectionOfTheKeyWithItsSnapshot()
    {
        var apiKey = Guid.NewGuid();
        Open("incident-1", apiKey, "incident");
        using var stop = new CancellationTokenSource();

        var back = _faults.ReturnedAsync(apiKey, ["trading", "scoreboard"], stop.Token);
        Open("trading-other", Guid.NewGuid(), "trading");
        Open("scoreboard-other", Guid.NewGuid(), "scoreboard");
        Open("trading-1", apiKey, "trading");
        _faults.Opened("scoreboard-1", apiKey, "scoreboard");
        Assert.False(back.IsCompleted);

        _faults.Bound("scoreboard-1");
        await back.WaitAsync(TimeSpan.FromSeconds(10));

        // Nothing to wait for where the connections are there already.
        Assert.True(_faults.ReturnedAsync(apiKey, ["trading"], stop.Token).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ConnectionTheHoldClosed_IsNoReceiver_AndNoReturn_WhileItsCloseIsUnderWay()
    {
        var run = NewRun(Guid.NewGuid());
        Open("trading-1", run.ApiKey, "trading");
        using var stop = new CancellationTokenSource();

        // The close of this test only notes the connection: it stays open, as one whose abort has not reached the hub yet.
        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.ConnectionHold, "trading")));
        Assert.True(await _faults.FireAsync(run, Directive(1, Directives.ConnectionRelease, "trading")));

        Assert.Empty(_faults.BoundOf(run.ApiKey));
        var back = _faults.ReturnedAsync(run.ApiKey, ["trading"], stop.Token);
        Assert.False(back.IsCompleted);

        _faults.Closed("trading-1");
        Open("trading-2", run.ApiKey, "trading");
        await back.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("trading-2", Assert.Single(_faults.BoundOf(run.ApiKey)).ConnectionId);
    }

    [Fact]
    public async Task ConnectThatOpensOnAHeldChannel_IsNotKept_AndOneOfAnotherKeyOrChannelIs()
    {
        var run = NewRun(Guid.NewGuid());
        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.ConnectionHold, "trading")));

        // Let through before the hold fired, it opens after it.
        Assert.False(_faults.Opened("trading-late", run.ApiKey, "trading"));
        Assert.Null(_faults.Find("trading-late"));
        Assert.True(_faults.Opened("incident-1", run.ApiKey, "incident"));
        Assert.True(_faults.Opened("trading-other", Guid.NewGuid(), "trading"));

        Assert.True(await _faults.FireAsync(run, Directive(1, Directives.ConnectionRelease, "trading")));
        Assert.True(_faults.Opened("trading-2", run.ApiKey, "trading"));
    }

    [Fact]
    public async Task HoldAndRelease_OfARunStoppedMeanwhile_LeaveItsManifestAsItEnded()
    {
        var run = NewRun(Guid.NewGuid());
        Assert.True(await _faults.FireAsync(run, Directive(0, Directives.ConnectionHold, "trading")));
        run.TryStop(_time.GetUtcNow());

        run.Held(Directive(1, Directives.ConnectionHold, "incident"), _time.GetUtcNow(), []);
        run.Released(Directive(2, Directives.ConnectionRelease, "trading"), _time.GetUtcNow());

        var held = Assert.Single(run.ToManifest()["summary"]!["connectionHolds"]!.AsArray())!;
        Assert.Null(held["releasedAt"]);
    }

    [Fact]
    public void ScriptClock_StandsStillFromTheInstantAReleaseWasDue_AndRunsOnBehindByTheWait()
    {
        var run = NewRun(Guid.NewGuid());
        var due = _time.GetUtcNow();
        Assert.Equal(due.AddSeconds(1), run.OnScriptClock(due.AddSeconds(1)));

        run.Stands(due);
        Assert.Equal(due, run.OnScriptClock(due.AddSeconds(5)));

        run.Returned(due.AddSeconds(5));
        Assert.Equal(due.AddSeconds(2), run.OnScriptClock(due.AddSeconds(7)));
    }

    [Fact]
    public async Task Directive_OfARunThatNoLongerPlays_DoesNotFire()
    {
        var run = NewRun(Guid.NewGuid());
        Open("trading-1", run.ApiKey, "trading");
        run.TryStop(_time.GetUtcNow());

        Assert.False(await _faults.FireAsync(run, Directive(0, Directives.ConnectionDrop, "trading")));
        Assert.False(await _faults.FireAsync(run, Directive(1, Directives.HeartbeatStop, "trading")));
        Assert.False(await _faults.FireAsync(run, Directive(2, Directives.ConnectionHold, "trading")));
        Assert.False(_faults.IsHeld(run.ApiKey, "trading"));

        Assert.Empty(_dropped);
        Assert.Empty(_faults.SilentConnections(HubKind.Trading));
        Assert.Empty(run.ToManifest()["summary"]!["directives"]!.AsArray());
    }

    private static ScriptEntry Directive(int index, string directive, params string[] channels) =>
        new(index, 0, null, null, directive, default) { Channels = channels };

    private void Open(string connectionId, Guid apiKey, string channel)
    {
        _faults.Opened(connectionId, apiKey, channel);
        _faults.Bound(connectionId);
    }

    private Run NewRun(Guid apiKey, string runId = "r-20261216-1000-0001")
    {
        var playedCase = new CaseEntry
        {
            CaseId = 1,
            Summary = new CaseSummary("1.0.0", "transport-faults", null, [], "Faults test.", "Finished", [], 3),
            Content = Encoding.UTF8.GetBytes("{}"),
        };
        var now = _time.GetUtcNow();
        var run = new Run(runId, apiKey, playedCase, 1, RunStart.Now, TimeSpan.FromSeconds(60), "3.0.0", now);
        run.TryStart(now);
        _runs.Add(run);
        return run;
    }
}
