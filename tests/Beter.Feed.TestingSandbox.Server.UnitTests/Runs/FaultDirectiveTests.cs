using System.Diagnostics;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Description;
using Beter.Feed.TestingSandbox.Server.UnitTests.Api;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using LateApexEarlySpeed.Json.Schema;
using Microsoft.AspNetCore.SignalR.Client;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The fault directives of a case script on the hubs of a test host: what a consumer of the
/// run's key sees, what a consumer of another key does not, and the timeline the run reports.
/// The cases are those of <c>Fixtures/runs</c>.
/// </summary>
public class FaultDirectiveTests : IClassFixture<SandboxHost>
{
    /// <summary>A heartbeat sent this long after a stop fired may still have been under way when it did.</summary>
    internal const long Slack = 150;

    private static readonly JsonValidator RunManifest =
        new(ContractResources.LoadSchemas()["../schemas/run-output/v1/run.schema.json"].ToJsonString());

    private readonly SandboxHost _host;

    public FaultDirectiveTests(SandboxHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task ConnectionDrop_AfterTheSecondSnapshotBatch_ClosesThatConnectionOnce_AndItsReconnectReceivesTheWholeSnapshot()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "drop-mid-snapshot");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        // The connect returns once every hub has ended its snapshot: on trading, after the drop and the reconnect.
        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 1, reconnects: true);
        await consumer.WaitForReconnectsAsync(ChannelNames.Trading, 1, RunsClient.Patience);
        await using var byTwo = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 2);
        await using var byOne = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 1);
        var manifest = await RunsClient.GetAsync(_host, runId);
        await RunsClient.StopAsync(_host, runId);

        // Two batches, the drop, then the three batches and the empty array of the reconnect.
        Assert.Equal(new[] { 1, 1, 1, 1, 1, 0 }, consumer.AllUpdates(ChannelNames.Trading).Select(items => items.GetArrayLength()));
        Assert.Equal(1, consumer.Reconnects(ChannelNames.Trading));
        Assert.Equal(HubConnectionState.Connected, consumer.State(ChannelNames.Trading));
        Assert.Equal(
            new[] { 101, 102, 103 },
            consumer.AllUpdates(ChannelNames.Trading).Skip(2).SelectMany(items => items.EnumerateArray()).Select(item => item.GetProperty("sportId").GetInt32()).Order());
        Assert.All(new[] { ChannelNames.Timetable, ChannelNames.Scoreboard, ChannelNames.Incident }, channel => Assert.Equal(0, consumer.Reconnects(channel)));

        // The directive fired once: later connections take their snapshot whole, each in its own batch size.
        Assert.Equal(new[] { 2, 1, 0 }, byTwo.AllUpdates(ChannelNames.Trading).Select(items => items.GetArrayLength()));
        Assert.Equal(new[] { 1, 1, 1, 0 }, byOne.AllUpdates(ChannelNames.Trading).Select(items => items.GetArrayLength()));
        var fired = Assert.Single(manifest.GetProperty("summary").GetProperty("directives").EnumerateArray());
        Assert.Equal(0, fired.GetProperty("scriptIndex").GetInt32());
        Assert.Equal("connectionDrop", fired.GetProperty("directive").GetString());
        Assert.Equal(new[] { "trading" }, fired.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
    }

    [Fact]
    public async Task HeartbeatStop_OnTrading_SilencesTradingForTheRunsKeyOnly_WhileTheOtherHubsBeatAndDataContinues_UntilTheResume()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "heartbeat-trading");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        await using var other = await FeedConsumer.ConnectAsync(_host, Guid.NewGuid());
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        var (stop, resume) = (FiredAt(manifest, 0), FiredAt(manifest, 1));
        await WaitForHeartbeatAfterAsync(consumer, ChannelNames.Trading, resume);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 3, RunsClient.Patience);

        // The timeline: both directives, at their offsets on the script clock.
        Assert.Null(RunManifest.Failure(manifest));
        var fired = manifest.GetProperty("summary").GetProperty("directives").EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 3 }, fired.Select(directive => directive.GetProperty("scriptIndex").GetInt32()));
        Assert.Equal(new[] { "heartbeatStop", "heartbeatResume" }, fired.Select(directive => directive.GetProperty("directive").GetString()));
        Assert.All(fired, directive => Assert.Equal(new[] { "trading" }, directive.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString())));
        var startedAt = RunsClient.Instant(manifest, "startedAt").ToUnixTimeMilliseconds();
        Assert.InRange(stop - startedAt, 1500 - 2, 1500 + 1500);
        Assert.InRange(resume - startedAt, 5500 - 2, 5500 + 1500);

        // The key of the run: trading is silent between the two, the other hubs beat, and data continues.
        Assert.DoesNotContain(consumer.Heartbeats(ChannelNames.Trading), sentAt => sentAt > stop + Slack && sentAt < resume);
        Assert.All(
            new[] { ChannelNames.Timetable, ChannelNames.Scoreboard, ChannelNames.Incident },
            channel => Assert.True(Between(consumer.Heartbeats(channel), stop, resume) >= 2, $"{channel} beat {Between(consumer.Heartbeats(channel), stop, resume)} times during the silence of trading."));
        // The entry at offset 0 is in the snapshot of trading or follows it, as the connect falls.
        Assert.Equal(
            new[] { 0, 2, 4 },
            consumer.Updates(ChannelNames.Trading).SelectMany(items => items.EnumerateArray()).Select(item => item.GetProperty("sportId").GetInt32()));

        // Another key beats on trading throughout.
        Assert.True(Between(other.Heartbeats(ChannelNames.Trading), stop, resume) >= 2);
    }

    [Fact]
    public async Task HeartbeatStop_LeftOpen_EndsWithItsRun()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "heartbeat-trading");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();
        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);

        var watch = Stopwatch.StartNew();
        while ((await RunsClient.GetAsync(_host, runId)).GetProperty("summary").GetProperty("directives").GetArrayLength() == 0)
        {
            Assert.True(watch.Elapsed < RunsClient.Patience, "The heartbeatStop did not fire.");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }

        await RunsClient.StopAsync(_host, runId);
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "stopped", RunsClient.Patience);

        await WaitForHeartbeatAfterAsync(consumer, ChannelNames.Trading, RunsClient.Instant(manifest, "finishedAt").ToUnixTimeMilliseconds());
        Assert.Single(manifest.GetProperty("summary").GetProperty("directives").EnumerateArray());
    }

    [Fact]
    public async Task ConnectionDrop_AtItsOffset_ClosesTheConnectionsOfTheRunsKeyOnTheNamedChannels_AndNoOther()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "drop-at-offset");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        await using var other = await FeedConsumer.ConnectAsync(_host, Guid.NewGuid());
        await consumer.WaitForStateAsync(ChannelNames.Trading, HubConnectionState.Disconnected, RunsClient.Patience);
        await consumer.WaitForStateAsync(ChannelNames.Scoreboard, HubConnectionState.Disconnected, RunsClient.Patience);
        var manifest = await RunsClient.GetAsync(_host, runId);
        await RunsClient.StopAsync(_host, runId);

        Assert.Equal(HubConnectionState.Connected, consumer.State(ChannelNames.Timetable));
        Assert.Equal(HubConnectionState.Connected, consumer.State(ChannelNames.Incident));
        Assert.All(FeedConsumer.Channels, channel => Assert.Equal(HubConnectionState.Connected, other.State(channel)));
        Assert.Null(RunManifest.Failure(manifest));
        var fired = Assert.Single(manifest.GetProperty("summary").GetProperty("directives").EnumerateArray());
        Assert.Equal(0, fired.GetProperty("scriptIndex").GetInt32());
        Assert.Equal("connectionDrop", fired.GetProperty("directive").GetString());
        Assert.Equal(new[] { "trading", "scoreboard" }, fired.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
        Assert.InRange(FiredAt(manifest, 0) - RunsClient.Instant(manifest, "startedAt").ToUnixTimeMilliseconds(), 5000 - 2, 5000 + 1500);
    }

    /// <summary>The instant, in Unix milliseconds, a directive of the timeline fired at.</summary>
    internal static long FiredAt(JsonElement manifest, int position) =>
        DateTimeOffset.Parse(
            manifest.GetProperty("summary").GetProperty("directives")[position].GetProperty("at").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    /// <summary>The number of heartbeats sent strictly between two instants.</summary>
    internal static int Between(IReadOnlyList<long> heartbeats, long from, long to) =>
        heartbeats.Count(sentAt => sentAt > from && sentAt < to);

    /// <summary>Waits until a hub has delivered a heartbeat sent after an instant.</summary>
    internal static async Task WaitForHeartbeatAfterAsync(FeedConsumer consumer, string channel, long instant)
    {
        var watch = Stopwatch.StartNew();
        while (!consumer.Heartbeats(channel).Any(sentAt => sentAt > instant))
        {
            Assert.True(watch.Elapsed < RunsClient.Patience, $"{channel} did not beat again within {RunsClient.Patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }
}
