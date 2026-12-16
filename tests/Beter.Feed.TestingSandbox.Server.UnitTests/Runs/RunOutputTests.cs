using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;
using Beter.Feed.TestingSandbox.Server.Description;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using Beter.Feed.TestingSandbox.Server.UnitTests.Api;
using LateApexEarlySpeed.Json.Schema;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The output of one run on its own: the lines it writes, the figures it keeps, the seal of
/// its terminal event, and what it does when its directory cannot be written.
/// </summary>
[Collection(SmallHosts.Name)]
public sealed class RunOutputTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, JsonObject> Schemas = ContractResources.LoadSchemas();
    private static readonly JsonValidator MessageLine = new(Schemas["../schemas/run-output/v1/message.schema.json"].ToJsonString());
    private static readonly JsonValidator EventLine = new(Schemas["../schemas/run-output/v1/event.schema.json"].ToJsonString());
    private static readonly DateTimeOffset At = new(2026, 12, 16, 10, 0, 0, 123, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "run-output-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _apiKey = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
        else if (File.Exists(_directory))
        {
            File.Delete(_directory);
        }
    }

    [Fact]
    public void Sent_WritesOneLinePerItemPerConnectionOfTheChannel_InSendOrder_AndEveryLineValidates()
    {
        using var output = new RunOutput(_directory);
        var bound = new[] { Connection("trading-1", ChannelNames.Trading), Connection("trading-2", ChannelNames.Trading, batchSize: 5), Connection("scoreboard-1", ChannelNames.Scoreboard) };
        var message = Update(ChannelNames.Trading, Trading("match-1", 10), Trading("match-1", 11));

        output.Played(message);
        output.Sent(At, bound, 7, message);

        var lines = Lines(RunOutput.MessagesFile);
        Assert.All(lines, line => Assert.Null(MessageLine.Failure(line)));
        Assert.Equal(new long[] { 1, 2, 3, 4 }, lines.Select(line => line.GetProperty("seq").GetInt64()));
        Assert.Equal(
            new[] { "trading-1 10", "trading-1 11", "trading-2 10", "trading-2 11" },
            lines.Select(line => $"{line.GetProperty("connectionId").GetString()} {line.GetProperty("offset").GetInt64()}"));
        Assert.All(lines, line =>
        {
            Assert.Equal("2026-12-16T10:00:00.123Z", line.GetProperty("at").GetString());
            Assert.Equal(ChannelNames.Trading, line.GetProperty("channel").GetString());
            Assert.Equal(1, line.GetProperty("msgType").GetInt32());
            Assert.Equal("match-1", line.GetProperty("matchId").GetString());
            Assert.Equal(7, line.GetProperty("scriptIndex").GetInt32());
            Assert.Equal(line.GetProperty("offset").GetInt64(), line.GetProperty("payload").GetProperty("offset").GetInt64());
            Assert.Equal("match-1", line.GetProperty("payload").GetProperty("id").GetString());
        });

        var events = Lines(RunOutput.EventsFile);
        Assert.All(events, line => Assert.Null(EventLine.Failure(line)));
        Assert.Equal(new[] { "connected", "connected", "connected" }, events.Select(Kind));
        Assert.Equal(JsonValueKind.Null, events[0].GetProperty("snapshotBatchSize").ValueKind);
        Assert.Equal(5, events[1].GetProperty("snapshotBatchSize").GetInt32());
        Assert.All(events, line => Assert.Equal(JsonValueKind.Null, line.GetProperty("offset").ValueKind));

        var summary = output.Summary([]);
        Assert.Equal(3, summary["connections"]!.GetValue<int>());
        Assert.Equal("""{"trading":{"sent":4,"byMsgType":{"1":4}}}""", summary["messages"]!.ToJsonString());
        Assert.Equal("""{"trading":{"first":10,"last":11,"resent":0}}""", summary["offsets"]!.ToJsonString());
    }

    [Fact]
    public void Offsets_CountAnOffsetSentAgain_OncePerSend_NotOncePerConnection()
    {
        using var output = new RunOutput(_directory);
        var first = Connection("trading-1", ChannelNames.Trading);
        var second = Connection("trading-2", ChannelNames.Trading);

        output.Sent(At, [first, second], 0, Update(ChannelNames.Trading, Trading("match-1", 30)));
        output.Sent(At, [first, second], 1, Update(ChannelNames.Trading, Trading("match-1", 12)));
        output.SentInSnapshot(At, Connection("trading-3", ChannelNames.Trading), 1, Trading("match-1", 12, msgType: 2));

        Assert.Equal("""{"first":12,"last":30,"resent":1}""", output.Summary([])["offsets"]![ChannelNames.Trading]!.ToJsonString());
        Assert.Equal("""{"sent":5,"byMsgType":{"1":4,"2":1}}""", output.Summary([])["messages"]![ChannelNames.Trading]!.ToJsonString());
    }

    [Fact]
    public void Played_KeepsPerMatch_TheLastState_TheMarketsOfTheLastTradingMessageByStatus_AndEachIncidentOnceByType()
    {
        using var output = new RunOutput(null);

        output.Played(Update(ChannelNames.Timetable, new TimeTableItemModel { Id = "match-1", Status = 1, Offset = 1 }));
        output.Played(Update(ChannelNames.Trading, Trading("match-1", 2, markets: [Market(1, 1), Market(3, 3)])));
        output.Played(Update(ChannelNames.Trading, Trading("match-1", 5, markets: [Market(1, 3), Market(2, 3), Market(2, 2), Market(3, 3), Market(), Market(0)])));
        output.Played(Update(ChannelNames.Trading, Trading("match-1", 3, msgType: 5, markets: [Market(1)])));
        output.Played(Update(ChannelNames.Incident, Incident("match-1", 1, "1029", 6), Incident("match-1", 2, "1055", 7)));
        output.Played(Update(ChannelNames.Incident, Incident("match-1", 1, "1030", 8), Incident("match-1", 3, "1055", 9)));
        output.Played(Update(ChannelNames.Timetable, new TimeTableItemModel { Id = "match-1", Status = 3, Offset = 10 }));
        output.Played(Update(ChannelNames.Timetable, new TimeTableItemModel { Id = "match-2", Status = 5, Offset = 11 }));
        output.Played(new PlaybackMessage(ChannelNames.Incident, HubMethods.OnSubscriptionsRemove, new[] { "match-1" }));

        var matches = output.Summary([])["matches"]!.AsArray();
        Assert.Equal(
            """{"matchId":"match-1","finalState":"Finished","marketsByStatus":{"Opened":1,"Removed":1,"Resulted":2,"Undefined":2},"incidentsByType":{"1030":1,"1055":2}}""",
            matches[0]!.ToJsonString());
        Assert.Equal(
            """{"matchId":"match-2","finalState":"Canceled","marketsByStatus":{"Opened":0,"Removed":0,"Resulted":0},"incidentsByType":{}}""",
            matches[1]!.ToJsonString());
    }

    [Fact]
    public void Sent_OfItemsAScriptSendsAsASnapshot_WritesSnapshotServedPerConnection_ByKind()
    {
        using var output = new RunOutput(_directory);
        var bound = new[] { Connection("trading-1", ChannelNames.Trading), Connection("trading-2", ChannelNames.Trading) };

        output.Sent(At, bound, null, Update(ChannelNames.Trading, Trading("match-1", 1, msgType: 3), Trading("match-2", 2, msgType: 3)));
        output.Sent(At, bound, 4, Update(ChannelNames.Trading, Trading("match-1", 1, msgType: 5)));
        output.Sent(At, bound, 5, Update(ChannelNames.Trading, Trading("match-1", 3, msgType: 4)));
        output.SnapshotServed(At, Connection("trading-3", ChannelNames.Trading), batches: 0, messages: 0);

        var served = Lines(RunOutput.EventsFile).Where(line => Kind(line) == "snapshotServed").ToArray();
        Assert.All(served, line => Assert.Null(EventLine.Failure(line)));
        Assert.Equal(
            new[]
            {
                "trading-1 BookingSnapshot 1 2", "trading-2 BookingSnapshot 1 2",
                "trading-1 RecoverySnapshot 1 1", "trading-2 RecoverySnapshot 1 1",
                "trading-3 ConnectionSnapshot 0 0",
            },
            served.Select(line => $"{line.GetProperty("connectionId").GetString()} {line.GetProperty("snapshot").GetString()} {line.GetProperty("batches").GetInt32()} {line.GetProperty("messages").GetInt32()}"));
        Assert.Equal("""{"connection":1,"recovery":2,"booking":2}""", output.Summary([])["snapshots"]!.ToJsonString());
        Assert.Equal(JsonValueKind.Null, Lines(RunOutput.MessagesFile)[0].GetProperty("scriptIndex").ValueKind);
        Assert.All(Lines(RunOutput.MessagesFile), line => Assert.Null(MessageLine.Failure(line)));
    }

    [Fact]
    public void SystemEventAndSubscriptionRemoval_LeaveNoLine_AndStillBindTheConnections()
    {
        using var output = new RunOutput(_directory);
        var bound = new[] { Connection("incident-1", ChannelNames.Incident) };

        output.Sent(At, bound, 0, new PlaybackMessage(ChannelNames.Incident, HubMethods.OnSubscriptionsRemove, new[] { "match-1" }));

        Assert.Empty(Lines(RunOutput.MessagesFile));
        Assert.Equal(new[] { "connected" }, Lines(RunOutput.EventsFile).Select(Kind));
    }

    [Fact]
    public void Directive_WritesDirectiveFired_AndForAHeartbeatDirectiveItsOwnLine_WithTheChannelsAndTheScriptIndex()
    {
        using var output = new RunOutput(_directory);

        output.Started(At);
        output.Directive(Entry(3, Directives.HeartbeatStop, ChannelNames.Trading), At);
        output.Directive(Entry(8, Directives.HeartbeatResume, ChannelNames.Trading), At);
        output.Directive(Entry(9, Directives.ConnectionDrop, ChannelNames.Trading, ChannelNames.Scoreboard), At);

        var events = Lines(RunOutput.EventsFile);
        Assert.All(events, line => Assert.Null(EventLine.Failure(line)));
        Assert.Equal(
            new[] { "runStarted", "directiveFired", "heartbeatStopped", "directiveFired", "heartbeatResumed", "directiveFired" },
            events.Select(Kind));
        Assert.Equal(Enumerable.Range(1, 6).Select(seq => (long)seq), events.Select(line => line.GetProperty("seq").GetInt64()));
        Assert.Equal("heartbeatStop", events[1].GetProperty("directive").GetString());
        Assert.Equal(3, events[2].GetProperty("scriptIndex").GetInt32());
        Assert.Equal(new[] { "trading" }, events[2].GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
        Assert.Equal(8, events[4].GetProperty("scriptIndex").GetInt32());
        Assert.Equal(new[] { "trading", "scoreboard" }, events[5].GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
    }

    [Fact]
    public void Disconnected_IsWrittenOnce_ForAConnectionTheTimelineNames()
    {
        using var output = new RunOutput(_directory);
        var connection = Connection("trading-1", ChannelNames.Trading);

        output.Disconnected("unknown", "client", At);
        output.Connected([connection], At);
        output.Connected([connection], At);
        output.Disconnected("trading-1", "server", At);
        output.Disconnected("trading-1", "client", At);

        var events = Lines(RunOutput.EventsFile);
        Assert.All(events, line => Assert.Null(EventLine.Failure(line)));
        Assert.Equal(new[] { "connected", "disconnected" }, events.Select(Kind));
        Assert.Equal("server", events[1].GetProperty("by").GetString());
        Assert.Equal(1, output.Summary([])["connections"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(RunStatus.Completed, "runCompleted")]
    [InlineData(RunStatus.Stopped, "runStopped")]
    [InlineData(RunStatus.Failed, "runFailed")]
    public void Finished_WritesTheTerminalEvent_AndSealsTheOutput(string status, string kind)
    {
        using var output = new RunOutput(_directory);
        var connection = Connection("trading-1", ChannelNames.Trading);
        output.Started(At);
        output.Sent(At, [connection], 0, Update(ChannelNames.Trading, Trading("match-1", 1)));

        output.Finished(status, At);
        var summary = output.Summary([]).ToJsonString();
        output.Sent(At, [connection, Connection("trading-2", ChannelNames.Trading)], 1, Update(ChannelNames.Trading, Trading("match-1", 2)));
        output.SentInSnapshot(At, Connection("trading-3", ChannelNames.Trading), 1, Trading("match-1", 2));
        output.SnapshotServed(At, Connection("trading-3", ChannelNames.Trading), 1, 1);
        output.Played(Update(ChannelNames.Timetable, new TimeTableItemModel { Id = "match-9", Status = 3, Offset = 9 }));
        output.Disconnected("trading-1", "client", At);
        output.Directive(Entry(2, Directives.HeartbeatStop, ChannelNames.Trading), At);

        Assert.Equal(new[] { "runStarted", "connected", kind }, Lines(RunOutput.EventsFile).Select(Kind));
        Assert.Single(Lines(RunOutput.MessagesFile));
        Assert.Equal(summary, output.Summary([]).ToJsonString());
    }

    [Fact]
    public async Task OpenLines_OfALiveOutput_GivesTheLinesWrittenSoFar_AndNothingOfALaterLine()
    {
        using var output = new RunOutput(_directory);
        var connection = Connection("trading-1", ChannelNames.Trading);
        output.Sent(At, [connection], 0, Update(ChannelNames.Trading, Trading("match-1", 1)));

        var (stream, length) = output.OpenLines(RunOutput.MessagesFile)!.Value;
        output.Sent(At, [connection], 1, Update(ChannelNames.Trading, Trading("match-1", 2)));
        var soFar = new byte[length];
        await using (stream)
        {
            await stream.ReadExactlyAsync(soFar);
        }

        var text = Encoding.UTF8.GetString(soFar);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        Assert.Equal(1, JsonDocument.Parse(text).RootElement.GetProperty("seq").GetInt64());
        Assert.Equal(2, Lines(RunOutput.MessagesFile).Length);
    }

    [Fact]
    public void WriteManifest_WritesTheBytesTheRunOperationReturns_AndLeavesNoDraft()
    {
        using var output = new RunOutput(_directory);
        var manifest = new JsonObject { ["runId"] = "r-1", ["status"] = "playing", ["note"] = "A vs B, 1–0" };

        output.WriteManifest(manifest);
        output.WriteManifest(new JsonObject { ["runId"] = "r-1", ["status"] = "completed", ["note"] = "A vs B, 1–0" });

        Assert.Equal(
            RunOutput.ManifestBytes(new JsonObject { ["runId"] = "r-1", ["status"] = "completed", ["note"] = "A vs B, 1–0" }),
            File.ReadAllBytes(Path.Combine(_directory, RunOutput.ManifestFile)));
        Assert.Equal(
            new[] { RunOutput.EventsFile, RunOutput.MessagesFile, RunOutput.ManifestFile },
            Directory.GetFiles(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void OutputWithoutADirectory_KeepsTheFigures_AndWritesNoFile()
    {
        using var output = new RunOutput(null);

        output.Started(At);
        output.Sent(At, [Connection("trading-1", ChannelNames.Trading)], 0, Update(ChannelNames.Trading, Trading("match-1", 1)));
        output.WriteManifest(new JsonObject());

        Assert.Null(output.Fault);
        Assert.Null(output.OpenLines(RunOutput.MessagesFile));
        Assert.Equal(1, output.Summary([])["connections"]!.GetValue<int>());
        Assert.Equal(1, output.Summary([])["messages"]![ChannelNames.Trading]!["sent"]!.GetValue<long>());
    }

    [Fact]
    public void DirectoryThatCannotBeMade_IsAFault_AndNoCallThrows()
    {
        File.WriteAllText(_directory, "a file where the directory would be");
        using var output = new RunOutput(Path.Combine(_directory, "r-1"));

        output.Started(At);
        output.Sent(At, [Connection("trading-1", ChannelNames.Trading)], 0, Update(ChannelNames.Trading, Trading("match-1", 1)));
        output.WriteManifest(new JsonObject());
        output.Finished(RunStatus.Failed, At);

        Assert.False(string.IsNullOrWhiteSpace(output.Fault));
        Assert.Equal(1, output.Summary([])["connections"]!.GetValue<int>());
    }

    [Fact]
    public void Delete_RemovesTheDirectory_AndTheOutputIsReadNoMore()
    {
        using var output = new RunOutput(_directory);
        output.Started(At);
        output.WriteManifest(new JsonObject());

        var left = output.Delete();
        var again = output.Delete();

        Assert.Null(left);
        Assert.Null(again);
        Assert.True(output.IsDeleted);
        Assert.False(Directory.Exists(_directory));
        Assert.Null(output.OpenLines(RunOutput.EventsFile));
    }

    [Fact]
    public void Delete_WhileAnotherProcessHoldsAFile_DoesNotThrow_AndSaysWhatIsLeft()
    {
        using var output = new RunOutput(_directory);
        output.Started(At);
        output.Finished(RunStatus.Completed, At);
        string left;
        using (new FileStream(Path.Combine(_directory, RunOutput.EventsFile), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            left = output.Delete();
        }

        // A file system that removes a file held open leaves nothing; one that refuses names the file.
        Assert.Equal(Directory.Exists(_directory), left is not null);
        Assert.True(output.IsDeleted);
        Assert.Null(output.OpenLines(RunOutput.EventsFile));
    }

    [Fact]
    public void WriteManifest_WhileAnotherProcessHoldsTheManifest_IsNoFault_AndLeavesNoDraft()
    {
        using var output = new RunOutput(_directory);
        output.WriteManifest(new JsonObject { ["status"] = "waiting" });
        using (new FileStream(Path.Combine(_directory, RunOutput.ManifestFile), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            output.WriteManifest(new JsonObject { ["status"] = "playing" });
        }

        output.WriteManifest(new JsonObject { ["status"] = "completed" }, last: true);

        Assert.Null(output.Fault);
        Assert.Equal("""{"status":"completed"}""", File.ReadAllText(Path.Combine(_directory, RunOutput.ManifestFile)));
        Assert.DoesNotContain(Directory.GetFiles(_directory), file => file.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void Sent_ToAConnectionTheTimelineClosed_WritesNoLineForIt()
    {
        using var output = new RunOutput(_directory);
        var gone = Connection("trading-1", ChannelNames.Trading);
        var open = Connection("trading-2", ChannelNames.Trading);
        output.Connected([gone, open], At);
        output.Disconnected("trading-1", "client", At);

        output.Sent(At, [gone, open], 0, Update(ChannelNames.Trading, Trading("match-1", 1)));
        output.SentInSnapshot(At, gone, 0, Trading("match-1", 1, msgType: 2));
        output.SnapshotServed(At, gone, 1, 1);

        Assert.Equal("trading-2", Assert.Single(Lines(RunOutput.MessagesFile)).GetProperty("connectionId").GetString());
        Assert.Equal(new[] { "connected", "connected", "disconnected" }, Lines(RunOutput.EventsFile).Select(Kind));
        Assert.Equal("""{"trading":{"first":1,"last":1,"resent":0}}""", output.Summary([])["offsets"]!.ToJsonString());
    }

    [Fact]
    public void ConnectionThatClosedBeforeTheRunTookItUp_IsNoneOfTheRuns()
    {
        using var output = new RunOutput(_directory);
        var closed = Connection("trading-1", ChannelNames.Trading);
        closed.Close();

        output.Connected([closed], At);
        output.Sent(At, [closed], 0, Update(ChannelNames.Trading, Trading("match-1", 1)));
        output.Disconnected("trading-1", "client", At);

        Assert.Empty(Lines(RunOutput.EventsFile));
        Assert.Empty(Lines(RunOutput.MessagesFile));
        Assert.Equal(0, output.Summary([])["connections"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(new[] { 1, 2, 3 }, "Opened")]
    [InlineData(new[] { 2, 3 }, "Resulted")]
    [InlineData(new[] { 2, 2 }, "Removed")]
    [InlineData(new[] { 0 }, "Undefined")]
    [InlineData(new int[0], "Undefined")]
    public void StatusOf_AMarket_IsDecidedByItsOutcomes(int[] outcomeStatuses, string expected)
    {
        Assert.Equal(expected, RunOutput.StatusOf(Market(outcomeStatuses)));
    }

    private static string Kind(JsonElement line) => line.GetProperty("kind").GetString();

    private static PlaybackMessage Update<T>(string channel, params T[] items) => new(channel, HubMethods.OnUpdate, items);

    private static TradingInfoModel Trading(string matchId, long offset, int msgType = 1, MarketModel[] markets = null) =>
        new() { Id = matchId, Offset = offset, MsgType = msgType, Markets = markets ?? [], Timestamp = 1720799400000 };

    private static IncidentModel Incident(string matchId, int index, string type, long offset) =>
        new() { Id = matchId, Index = index, Type = type, Offset = offset, MsgType = 1 };

    private static MarketModel Market(params int[] outcomeStatuses) =>
        new() { Id = "market", Outcomes = outcomeStatuses.Select(status => new OutcomeModel { Id = "outcome", Status = status }).ToArray() };

    private static ScriptEntry Entry(int index, string directive, params string[] channels) =>
        new(index, 0, null, null, directive, default) { Channels = channels };

    private RunConnection Connection(string connectionId, string channel, int? batchSize = null) =>
        new(connectionId, _apiKey, channel, "json", batchSize) { Bound = true };

    private JsonElement[] Lines(string file)
    {
        using var stream = new FileStream(Path.Combine(_directory, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }
}
