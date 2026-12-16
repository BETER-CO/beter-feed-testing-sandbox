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
    public async Task Directive_OfARunThatNoLongerPlays_DoesNotFire()
    {
        var run = NewRun(Guid.NewGuid());
        Open("trading-1", run.ApiKey, "trading");
        run.TryStop(_time.GetUtcNow());

        Assert.False(await _faults.FireAsync(run, Directive(0, Directives.ConnectionDrop, "trading")));
        Assert.False(await _faults.FireAsync(run, Directive(1, Directives.HeartbeatStop, "trading")));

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
