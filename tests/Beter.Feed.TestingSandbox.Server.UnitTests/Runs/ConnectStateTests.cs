using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// What a consumer receives when it connects: the snapshot of the state of the runs of its
/// key at that moment, then the later messages. The cases are those of <c>Fixtures/runs</c>;
/// the sportId of an initial item is 100 and up, of a script item the script index of its entry.
/// </summary>
public class ConnectStateTests : IClassFixture<SandboxHost>
{
    private const int ConnectionSnapshot = 2;
    private const int BookingSnapshot = 3;
    private const int RecoverySnapshot = 5;

    private readonly SandboxHost _host;

    public ConnectStateTests(SandboxHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task FirstConnection_ReceivesTheInitialStateAsItsSnapshot_ThenTheUpdates_AndALateOneTheStateAtThatMoment()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "connect-state");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        await using var first = await FeedConsumer.ConnectAsync(_host, apiKey);
        await first.WaitForAfterSnapshotAsync(ChannelNames.Trading, 1, RunsClient.Patience);
        await first.WaitForAfterSnapshotAsync(ChannelNames.Scoreboard, 1, RunsClient.Patience);
        await using var late = await FeedConsumer.ConnectAsync(_host, apiKey);
        await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        await first.WaitForAfterSnapshotAsync(ChannelNames.Trading, 2, RunsClient.Patience);
        await late.WaitForAfterSnapshotAsync(ChannelNames.Trading, 1, RunsClient.Patience);
        await late.WaitForAfterSnapshotAsync(ChannelNames.Incident, 1, RunsClient.Patience);
        await late.WaitForAfterSnapshotAsync(ChannelNames.Timetable, 1, RunsClient.Patience);

        // The first connection: the initial state, then every update.
        Assert.Equal(new[] { 100 }, SportIds(first.Snapshot(ChannelNames.Timetable)));
        Assert.Equal(new[] { 101 }, SportIds(first.Snapshot(ChannelNames.Trading)));
        Assert.Equal(new[] { 102 }, SportIds(first.Snapshot(ChannelNames.Scoreboard)));
        Assert.Equal(new[] { 103, 104 }, SportIds(first.Snapshot(ChannelNames.Incident)));
        Assert.All(FeedConsumer.Channels, channel => Assert.All(first.Snapshot(channel), item => Assert.Equal(ConnectionSnapshot, MsgType(item))));
        Assert.Equal(new[] { 0, 2 }, SportIds(first.AfterSnapshot(ChannelNames.Trading).SelectMany(Items)));
        Assert.Equal(new[] { 1 }, SportIds(first.AfterSnapshot(ChannelNames.Scoreboard).SelectMany(Items)));
        Assert.Equal(new[] { 3 }, SportIds(first.AfterSnapshot(ChannelNames.Incident).SelectMany(Items)));
        Assert.Equal(new[] { 4 }, SportIds(first.AfterSnapshot(ChannelNames.Timetable).SelectMany(Items)));

        // The late connection: the state the first two updates left, then only the later ones.
        Assert.Equal(new[] { 100 }, SportIds(late.Snapshot(ChannelNames.Timetable)));
        Assert.Equal(new[] { 0 }, SportIds(late.Snapshot(ChannelNames.Trading)));
        Assert.Equal(new[] { 1 }, SportIds(late.Snapshot(ChannelNames.Scoreboard)));
        Assert.Equal(new[] { 103, 104 }, SportIds(late.Snapshot(ChannelNames.Incident)));
        Assert.All(FeedConsumer.Channels, channel => Assert.All(late.Snapshot(channel), item => Assert.Equal(ConnectionSnapshot, MsgType(item))));
        Assert.Equal(new[] { 2 }, SportIds(late.AfterSnapshot(ChannelNames.Trading).SelectMany(Items)));
        Assert.Empty(late.AfterSnapshot(ChannelNames.Scoreboard));
        Assert.Equal(new[] { 3 }, SportIds(late.AfterSnapshot(ChannelNames.Incident).SelectMany(Items)));
        Assert.Equal(new[] { 4 }, SportIds(late.AfterSnapshot(ChannelNames.Timetable).SelectMany(Items)));

        // The same State carries the same offset and the same match id on both connections.
        Assert.Equal(Offset(first.AfterSnapshot(ChannelNames.Trading)[0][0]), Offset(late.Snapshot(ChannelNames.Trading)[0]));
        Assert.Equal(Offset(first.Snapshot(ChannelNames.Timetable)[0]), Offset(late.Snapshot(ChannelNames.Timetable)[0]));
        Assert.Equal(first.Snapshot(ChannelNames.Incident).Select(Offset), late.Snapshot(ChannelNames.Incident).Select(Offset));
        Assert.Single(FeedConsumer.Channels.SelectMany(channel => first.Updates(channel).Concat(late.Updates(channel))).SelectMany(Items).Select(Id).Distinct());
    }

    [Fact]
    public async Task RunStartedNow_JoinedLate_GivesTheStateAtThatMoment_ThenOnlyTheLaterUpdates()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "connect-state");
        var apiKey = Guid.NewGuid();
        await using var witness = await FeedConsumer.ConnectAsync(_host, apiKey);
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString(), start = "now" });
        var runId = run.GetProperty("runId").GetString();

        // The witness tells when the entries of 3 s are out; the consumer joins between them and those of 9 s.
        await witness.WaitForAfterSnapshotAsync(ChannelNames.Trading, 2, RunsClient.Patience);
        await witness.WaitForAfterSnapshotAsync(ChannelNames.Scoreboard, 2, RunsClient.Patience);
        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        await consumer.WaitForAfterSnapshotAsync(ChannelNames.Trading, 1, RunsClient.Patience);

        Assert.Equal(new[] { 0 }, SportIds(consumer.Snapshot(ChannelNames.Trading)));
        Assert.Equal(new[] { 1 }, SportIds(consumer.Snapshot(ChannelNames.Scoreboard)));
        Assert.Equal(new[] { 100 }, SportIds(consumer.Snapshot(ChannelNames.Timetable)));
        Assert.Equal(new[] { 103, 104 }, SportIds(consumer.Snapshot(ChannelNames.Incident)));
        Assert.All(FeedConsumer.Channels, channel => Assert.All(consumer.Snapshot(channel), item => Assert.Equal(ConnectionSnapshot, MsgType(item))));
        Assert.Equal(new[] { 2 }, SportIds(consumer.AfterSnapshot(ChannelNames.Trading).SelectMany(Items)));
        Assert.Empty(consumer.AfterSnapshot(ChannelNames.Scoreboard));
    }

    [Fact]
    public async Task Snapshot_ComesInBatchesOfTheConnectionsOwnSize_EndedByTheEmptyArray()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "three-matches");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });

        await using var byTwo = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 2);
        await using var byOne = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 1);
        await using var unset = await FeedConsumer.ConnectAsync(_host, apiKey);
        await using var zero = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 0);
        await using var wide = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 50);
        await RunsClient.StopAsync(_host, run.GetProperty("runId").GetString());

        Assert.Equal(new[] { 2, 1 }, Sizes(byTwo));
        Assert.Equal(new[] { 1, 1, 1 }, Sizes(byOne));
        Assert.Equal(new[] { 3 }, Sizes(unset));
        Assert.Equal(new[] { 3 }, Sizes(zero));
        Assert.Equal(new[] { 3 }, Sizes(wide));
        foreach (var consumer in new[] { byTwo, byOne, unset, zero, wide })
        {
            Assert.Equal(new[] { 101, 102, 103 }, SportIds(consumer.Snapshot(ChannelNames.Trading)).Order());
            Assert.Equal(0, consumer.AllUpdates(ChannelNames.Trading)[Sizes(consumer).Length].GetArrayLength());

            // A channel with no state has the empty array alone.
            Assert.Equal(new[] { 0 }, consumer.AllUpdates(ChannelNames.Scoreboard).Select(items => items.GetArrayLength()));
        }

        static int[] Sizes(FeedConsumer consumer) =>
            consumer.SnapshotBatches(ChannelNames.Trading).Select(items => items.GetArrayLength()).ToArray();
    }

    [Fact]
    public async Task ConnectionOpenBeforeTheClockStarts_ReceivesTheInitialStateAsBookingSnapshot()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "connect-state");
        var apiKey = Guid.NewGuid();
        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);

        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        await consumer.WaitForAfterSnapshotAsync(ChannelNames.Trading, 2, RunsClient.Patience);
        await consumer.WaitForAfterSnapshotAsync(ChannelNames.Incident, 1, RunsClient.Patience);
        await RunsClient.StopAsync(_host, run.GetProperty("runId").GetString());

        Assert.All(FeedConsumer.Channels, channel => Assert.Empty(consumer.Snapshot(channel)));
        var trading = consumer.AfterSnapshot(ChannelNames.Trading).SelectMany(Items).ToArray();
        Assert.Equal(new[] { (101, BookingSnapshot), (0, 1) }, trading.Take(2).Select(item => (SportId(item), MsgType(item))));
        var incident = consumer.AfterSnapshot(ChannelNames.Incident)[0];
        Assert.Equal(new[] { (103, BookingSnapshot), (104, BookingSnapshot) }, Items(incident).Select(item => (SportId(item), MsgType(item))));
        Assert.Equal((100, BookingSnapshot), Assert.Single(consumer.AfterSnapshot(ChannelNames.Timetable).SelectMany(Items).Select(item => (SportId(item), MsgType(item)))));
        Assert.True(Offset(trading[0]) < Offset(trading[1]));
    }

    [Fact]
    public async Task ScriptedSnapshots_GoOutAsRecorded_RepeatTheOffsetOfTheirState_AndALateConnectionGetsTheStateAsMsgType2()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "scripted-snapshots");
        var apiKey = Guid.NewGuid();
        await using var open = await FeedConsumer.ConnectAsync(_host, apiKey);
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        await open.WaitForAfterSnapshotAsync(ChannelNames.Trading, 3, RunsClient.Patience);
        await using var late = await FeedConsumer.ConnectAsync(_host, apiKey);
        await using var later = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 1);
        await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        await open.WaitForAfterSnapshotAsync(ChannelNames.Trading, 4, RunsClient.Patience);
        await late.WaitForAfterSnapshotAsync(ChannelNames.Trading, 1, RunsClient.Patience);

        var trading = open.AfterSnapshot(ChannelNames.Trading).SelectMany(Items).ToArray();
        var first = Offset(trading[0]);

        // The open connection: every entry as recorded; the RecoverySnapshot repeats the offset of
        // the State it carries, below the fresher Update; no snapshot took a number of the counter.
        Assert.Equal(new[] { (0, 1), (2, 1), (3, RecoverySnapshot), (4, 1) }, trading.Select(item => (SportId(item), MsgType(item))));
        Assert.Equal(new[] { first, first + 2, first, first + 3 }, trading.Select(Offset));
        var booking = Assert.Single(open.AfterSnapshot(ChannelNames.Scoreboard).SelectMany(Items));
        Assert.Equal((1, BookingSnapshot, first + 1), (SportId(booking), MsgType(booking), Offset(booking)));

        // A late connection: the booked State as msgType 2 with the offset it was sent with, and
        // the trading State the RecoverySnapshot did not move back.
        foreach (var consumer in new[] { late, later })
        {
            var scoreboard = Assert.Single(consumer.Snapshot(ChannelNames.Scoreboard));
            Assert.Equal((1, ConnectionSnapshot, first + 1), (SportId(scoreboard), MsgType(scoreboard), Offset(scoreboard)));
            var state = Assert.Single(consumer.Snapshot(ChannelNames.Trading));
            Assert.Equal((2, ConnectionSnapshot, first + 2), (SportId(state), MsgType(state), Offset(state)));
            var after = Assert.Single(consumer.AfterSnapshot(ChannelNames.Trading).SelectMany(Items));
            Assert.Equal((4, 1, first + 3), (SportId(after), MsgType(after), Offset(after)));
        }
    }

    [Fact]
    public async Task ConnectionOfAKeyWithoutARun_ReceivesTheEmptyArrayAlone_AndSoDoesOneAfterTheRunEnded()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "four-channels");
        var apiKey = Guid.NewGuid();
        await using var before = await FeedConsumer.ConnectAsync(_host, apiKey);
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString(), acceleration = 20 });
        await RunsClient.WaitForStatusAsync(_host, run.GetProperty("runId").GetString(), "completed", RunsClient.Patience);

        await using var after = await FeedConsumer.ConnectAsync(_host, apiKey);

        Assert.All(FeedConsumer.Channels, channel => Assert.Empty(before.Snapshot(channel)));
        Assert.All(FeedConsumer.Channels, channel => Assert.Empty(after.Updates(channel)));
        Assert.All(FeedConsumer.Channels, channel => Assert.Single(after.AllUpdates(channel)));
    }

    private static IEnumerable<JsonElement> Items(JsonElement update) => update.EnumerateArray();

    private static int SportId(JsonElement item) => item.GetProperty("sportId").GetInt32();

    private static int[] SportIds(IEnumerable<JsonElement> items) => items.Select(SportId).ToArray();

    private static int MsgType(JsonElement item) => item.GetProperty("msgType").GetInt32();

    private static long Offset(JsonElement item) => item.GetProperty("offset").GetInt64();

    private static string Id(JsonElement item) => item.GetProperty("id").GetString();
}
