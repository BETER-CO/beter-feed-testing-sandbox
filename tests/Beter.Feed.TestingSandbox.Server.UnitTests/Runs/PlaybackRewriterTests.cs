using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models.GlobalEvents;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.Scoreboards;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;
using Beter.Feed.TestingSandbox.Server.Runs;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The rewrite of the ids, offsets and timestamps of one run, on a script of one recorded
/// match "m1" whose first items carry the recorded times below, and on a script of two
/// matches, the second booked after the first is deleted.
/// </summary>
public class PlaybackRewriterTests
{
    private const long TimeTableBase = 1_720_000_000_000;
    private const long TradingBase = 1_720_000_000_100;
    private const long ScoreboardBase = 1_720_000_000_500;

    // 2024-07-03T09:46:40.000Z is TimeTableBase.
    private const string Script = """
        {
          "script": [
            { "at": 0, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m1", "sportId": 6, "status": 1, "startDate": "2024-07-03T10:46:40Z", "timestamp": 1720000000000, "msgType": 1, "offset": 70, "name": { "en": "A vs B" } } ] },
            { "at": 100, "channel": "trading", "messageType": "trading", "value": [
              { "id": "m1", "sportId": 6, "tradingStatus": 1, "markets": [ { "id": "mk", "outcomes": [ { "id": "o", "price": 1.5, "prices": { "decimal": 1.53, "american": "-188" } } ] } ], "timestamp": 1720000000100, "msgType": 1, "offset": 71 } ] },
            { "at": 500, "channel": "scoreboard", "messageType": "scoreboard", "value": [
              { "id": "m1", "sportId": 6, "stage": 2, "timer": { "timeStamp": 5, "timerValue": 300, "enabled": true }, "timestamp": 1720000000500, "msgType": 1, "offset": 72 } ] },
            { "at": 900, "channel": "incident", "messageType": "incident", "value": [
              { "id": "m1", "sportId": 6, "index": 3, "type": "1029", "date": "2024-07-03T09:46:40.900Z", "msgType": 1, "offset": 73 } ] },
            { "at": 1000, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m1", "status": 2, "startDate": "2024-07-03T10:46:42Z", "timestamp": 1720000002000, "msgType": 2, "offset": 74 } ] },
            { "at": 1000, "channel": "trading", "messageType": "trading", "value": [
              { "id": "m1", "timestamp": 1720000004100, "msgType": 1, "offset": 75 },
              { "id": "m1", "timestamp": 1720000004200, "msgType": 3, "offset": 76 } ] },
            { "at": 2000, "channel": "scoreboard", "messageType": "scoreboard", "value": [
              { "id": "m1", "timestamp": 1720000002500, "msgType": 1, "offset": 77 } ] },
            { "at": 2000, "channel": "incident", "messageType": "incident", "value": [
              { "id": "m1", "index": 4, "type": "1", "date": "2024-07-03T09:46:42.900Z", "msgType": 1, "offset": 78 } ] },
            { "at": 3000, "channel": "incident", "messageType": "system_event", "value": [ { "id": "m1", "eventType": 1, "eventValue": 1 }, { "id": "m2", "eventType": 1, "eventValue": 2 } ] },
            { "at": 3000, "channel": "trading", "messageType": "subscriptions_removed", "value": { "ids": ["m1", "m3"] } },
            { "at": 4000, "channel": "time_table", "messageType": "time_table", "value": [ { "id": "m1", "timestamp": 1720000005000, "msgType": 1 } ] }
          ]
        }
        """;

    // Two matches with one recorded startDate: "m1" is deleted 96 s in, "m2" is booked 3 s later.
    private const string PairScript = """
        {
          "script": [
            { "at": 0, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m1", "status": 1, "startDate": "2024-07-03T10:46:40Z", "timestamp": 1720000000000, "msgType": 1 } ] },
            { "at": 100, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "timestamp": 1720000000100, "msgType": 1 } ] },
            { "at": 500, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "index": 1, "type": "1", "date": "2024-07-03T09:46:40.500Z", "msgType": 1 } ] },
            { "at": 96000, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m1", "status": 5, "startDate": "2024-07-03T10:46:40Z", "deleted": "2024-07-04T03:00:00Z", "timestamp": 1720000096000, "msgType": 1 } ] },
            { "at": 99000, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m2", "status": 1, "startDate": "2024-07-03T10:46:40Z", "timestamp": 1720000099000, "msgType": 1 } ] },
            { "at": 99500, "channel": "trading", "messageType": "trading", "value": [ { "id": "m2", "timestamp": 1720000099600, "msgType": 1 } ] },
            { "at": 100000, "channel": "incident", "messageType": "incident", "value": [ { "id": "m2", "index": 1, "type": "1", "date": "2024-07-03T09:48:20Z", "msgType": 1 } ] }
          ]
        }
        """;

    private static readonly DateTimeOffset StartedAt = new(2026, 11, 12, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Script_IsOrderedByAt_AndTakesTheBaseOfEachChannelFromItsFirstItem()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(Script));

        Assert.Equal(Enumerable.Range(0, 11), script.Timeline.Select(entry => entry.Index));
        Assert.Equal(TimeTableBase, script.Bases[ChannelNames.Timetable]);
        Assert.Equal(TradingBase, script.Bases[ChannelNames.Trading]);
        Assert.Equal(ScoreboardBase, script.Bases[ChannelNames.Scoreboard]);
        Assert.Equal(TimeTableBase + 900, script.Bases[ChannelNames.Incident]);
    }

    [Fact]
    public void Script_OfTwoMatches_HasOneBasePerChannel_TheFirstItemOfTheChannel()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(PairScript));

        Assert.Equal(3, script.Bases.Count);
        Assert.Equal(TimeTableBase, script.Bases[ChannelNames.Timetable]);
        Assert.Equal(TradingBase, script.Bases[ChannelNames.Trading]);
        Assert.Equal(TimeTableBase + 500, script.Bases[ChannelNames.Incident]);
    }

    [Fact]
    public void Script_TakesTheBaseOfAChannelItNeverSends_FromTheFirstInitialStateItemOfThatChannel()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse("""
            {
              "initialState": { "matches": [
                { "time_table": { "id": "m1", "timestamp": 1720000000300 }, "trading": { "id": "m1", "timestamp": 1720000000400 } },
                { "time_table": { "id": "m2", "timestamp": 1720000000700 } } ] },
              "script": [ { "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "m2", "timestamp": 1720000000900, "msgType": 1 } ] } ]
            }
            """));

        Assert.Equal(TimeTableBase + 300, script.Bases[ChannelNames.Timetable]);
        Assert.Equal(TimeTableBase + 900, script.Bases[ChannelNames.Trading]);

        var rewriter = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases);
        var initial = script.InitialState.Select(rewriter.RewriteInitial).ToArray();
        var started = StartedAt.ToUnixTimeMilliseconds();
        Assert.Equal(started, Item<TimeTableItemModel>(initial[0]).Timestamp);
        Assert.Equal(started - 500, Item<TradingInfoModel>(initial[1]).Timestamp);
        Assert.Equal(started + 400, Item<TimeTableItemModel>(initial[2]).Timestamp);
    }

    [Fact]
    public void Script_SortsByAtStably_AndLeavesOutADirectiveThatWaitsForAnEvent()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse("""
            { "script": [
              { "at": 2000, "channel": "trading", "messageType": "trading", "value": [] },
              { "after": { "event": "snapshotServed", "batch": 1 }, "directive": "connectionDrop", "channels": ["trading"] },
              { "at": 1000, "directive": "heartbeatStop", "channels": ["trading"] },
              { "at": 1000, "channel": "incident", "messageType": "incident", "value": [] }
            ] }
            """));

        int[] order = [2, 3, 0];
        Assert.Equal(order, script.Timeline.Select(entry => entry.Index));
        Assert.True(script.Timeline[0].IsDirective);
        Assert.Equal(new[] { "trading" }, script.Timeline[0].Channels);
        var waiting = Assert.Single(script.Waiting);
        Assert.Equal((1, "connectionDrop", 1), (waiting.Index, waiting.Directive, waiting.AfterBatch));
        Assert.Equal(new[] { "trading" }, waiting.Channels);
    }

    [Theory]
    [InlineData("""{ "at": 0, "directive": "reconnect", "channels": ["trading"] }""", "directive is not connectionDrop, connectionHold, connectionRelease, heartbeatStop, heartbeatResume, retentionEnd or recoveryWait")]
    [InlineData("""{ "after": { "event": "snapshotServed", "batch": 1 }, "directive": "retentionEnd" }""", "a retentionEnd and a recoveryWait carry at, not after")]
    [InlineData("""{ "after": { "event": "snapshotServed", "batch": 1 }, "directive": "recoveryWait" }""", "a retentionEnd and a recoveryWait carry at, not after")]
    [InlineData("""{ "at": 0, "directive": "retentionEnd", "channels": ["trading"] }""", "a retentionEnd and a recoveryWait name no channels")]
    [InlineData("""{ "at": 0, "directive": "recoveryWait", "channels": [] }""", "a retentionEnd and a recoveryWait name no channels")]
    [InlineData("""{ "directive": "recoveryWait" }""", "a directive carries either at or after")]
    [InlineData("""{ "after": { "event": "snapshotServed", "batch": 1 }, "directive": "connectionHold", "channels": ["trading"] }""", "a connectionHold and a connectionRelease carry at, not after")]
    [InlineData("""{ "after": { "event": "snapshotServed", "batch": 1 }, "directive": "connectionRelease", "channels": ["trading"] }""", "a connectionHold and a connectionRelease carry at, not after")]
    [InlineData("""{ "at": 0, "directive": "heartbeatStop" }""", "a directive names at least one of the channels")]
    [InlineData("""{ "at": 0, "directive": "heartbeatStop", "channels": [] }""", "a directive names at least one of the channels")]
    [InlineData("""{ "at": 0, "directive": "heartbeatStop", "channels": ["odds"] }""", "a directive names at least one of the channels")]
    [InlineData("""{ "directive": "connectionDrop", "channels": ["trading"] }""", "a directive carries either at or after")]
    [InlineData("""{ "at": 0, "after": { "event": "snapshotServed", "batch": 1 }, "directive": "connectionDrop", "channels": ["trading"] }""", "a directive carries either at or after")]
    [InlineData("""{ "after": { "event": "connected", "batch": 1 }, "directive": "connectionDrop", "channels": ["trading"] }""", "after names the event snapshotServed and a batch from 1 up")]
    [InlineData("""{ "after": { "event": "snapshotServed", "batch": 0 }, "directive": "connectionDrop", "channels": ["trading"] }""", "after names the event snapshotServed and a batch from 1 up")]
    public void Script_RefusesADirectiveItCannotFire_NamingTheScriptIndex(string entry, string cause)
    {
        var defect = Assert.Throws<InvalidDataException>(() => CaseScript.Parse(JsonDocument.Parse($"{{ \"script\": [ {entry} ] }}")));

        Assert.StartsWith("script entry 0: " + cause, defect.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_RefusesAHoldOnAChannelOfAnEarlierHoldNotYetReleasedOnEveryChannel_NamingTheScriptIndex()
    {
        const string Holds = """
            { "script": [
              { "at": 0, "directive": "connectionHold", "channels": ["trading", "scoreboard"] },
              { "at": 100, "directive": "connectionRelease", "channels": ["trading"] },
              { "at": 200, "directive": "connectionHold", "channels": ["trading"] },
              { "at": 300, "directive": "connectionRelease", "channels": ["trading", "scoreboard"] } ] }
            """;

        var defect = Assert.Throws<InvalidDataException>(() => CaseScript.Parse(JsonDocument.Parse(Holds)));

        Assert.StartsWith(
            "script entry 2: a connectionHold names a channel of an earlier connectionHold that is not yet released on every channel it names",
            defect.Message,
            StringComparison.Ordinal);

        // Released on every channel, the first hold leaves its channels to the next.
        using var script = CaseScript.Parse(JsonDocument.Parse(Holds.Replace("\"at\": 200", "\"at\": 400", StringComparison.Ordinal)));
        Assert.Equal(4, script.Timeline.Count);
    }

    [Fact]
    public void Rewrite_AfterTheScriptClockStoodStill_MovesTimestampsAndIncidentDatesByTheWait_AndLeavesEveryStartDate()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(PairScript));
        var straight = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases);
        var waited = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases) { Paused = 4000 };

        var before = script.Timeline.Select(straight.Rewrite).ToArray();
        var after = script.Timeline.Select(waited.Rewrite).ToArray();

        foreach (var index in new[] { 0, 3, 4 })
        {
            Assert.Equal(Item<TimeTableItemModel>(before[index]).Timestamp + 4000, Item<TimeTableItemModel>(after[index]).Timestamp);
            Assert.Equal(Item<TimeTableItemModel>(before[index]).StartDate, Item<TimeTableItemModel>(after[index]).StartDate);
        }

        Assert.Equal(Item<TradingInfoModel>(before[1]).Timestamp + 4000, Item<TradingInfoModel>(after[1]).Timestamp);
        Assert.Equal(Item<IncidentModel>(before[2]).Date.AddSeconds(4), Item<IncidentModel>(after[2]).Date);
    }

    [Fact]
    public void Rewrite_GivesARecordedMatchOneNewGuid_OnEveryChannel_SystemEventsAndRemovedSubscriptionsIncluded()
    {
        var (script, rewriter) = Rewriter(1);
        using (script)
        {
            var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();
            var newId = rewriter.MatchIds["m1"];

            Assert.True(Guid.TryParse(newId, out var guid) && guid.ToString("D") == newId);
            Assert.All(messages.Take(8), message => Assert.All(Ids(message.Payload), id => Assert.Equal(newId, id)));
            var events = Assert.IsType<GlobalMessageModel[]>(messages[8].Payload);
            Assert.Equal(HubMethods.OnSystemEvent, messages[8].Method);
            Assert.Equal(newId, events[0].Id);
            Assert.Equal(rewriter.MatchIds["m2"], events[1].Id);
            var removed = Assert.IsType<string[]>(messages[9].Payload);
            Assert.Equal(HubMethods.OnSubscriptionsRemove, messages[9].Method);
            Assert.Equal(new[] { newId, rewriter.MatchIds["m3"] }, removed);
            Assert.Equal(3, rewriter.MatchIds.Values.Distinct().Count());
        }
    }

    [Fact]
    public void Rewrite_OfTwoRuns_NeverSharesAMatchId()
    {
        var (first, one) = Rewriter(1);
        var (second, other) = Rewriter(1);
        using (first)
        using (second)
        {
            one.Rewrite(first.Timeline[0]);
            other.Rewrite(second.Timeline[0]);

            Assert.NotEqual(one.MatchIds["m1"], other.MatchIds["m1"]);
        }
    }

    [Fact]
    public void Rewrite_NumbersAnUpdateWithTheNextOffset_AndRepeatsTheKeptOneForAnyOtherMsgType()
    {
        var offsets = new OffsetSequence();
        var (script, rewriter) = Rewriter(1, offsets);
        using (script)
        {
            var timeTable = (TimeTableItemModel[])rewriter.Rewrite(script.Timeline[0]).Payload;
            var trading = (TradingInfoModel[])rewriter.Rewrite(script.Timeline[1]).Payload;
            var timeTableAgain = (TimeTableItemModel[])rewriter.Rewrite(script.Timeline[4]).Payload;
            var tradingAgain = (TradingInfoModel[])rewriter.Rewrite(script.Timeline[5]).Payload;
            var timeTableLast = (TimeTableItemModel[])rewriter.Rewrite(script.Timeline[10]).Payload;

            Assert.Equal(1, timeTable[0].Offset);
            Assert.Equal(2, trading[0].Offset);
            Assert.Equal(1, timeTableAgain[0].Offset);
            Assert.Equal(3, tradingAgain[0].Offset);
            Assert.Equal(3, tradingAgain[1].Offset);
            Assert.Equal(4, timeTableLast[0].Offset);
        }
    }

    [Fact]
    public void Rewrite_TakesTheNextOffsetForANonUpdateWithNoKeptOffset_FromTheCounterSharedByEveryRun()
    {
        var offsets = new OffsetSequence();
        var (first, one) = Rewriter(1, offsets);
        var (second, other) = Rewriter(1, offsets);
        using (first)
        using (second)
        {
            var snapshot = Item<TimeTableItemModel>(one.Rewrite(first.Timeline[4]));
            var update = Item<TimeTableItemModel>(other.Rewrite(second.Timeline[0]));
            var again = Item<TimeTableItemModel>(one.Rewrite(first.Timeline[0]));

            Assert.Equal(1, snapshot.Offset);
            Assert.Equal(2, update.Offset);
            Assert.Equal(3, again.Offset);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public void Rewrite_MovesEveryTimestampOntoTheRunClock_ScaledByTheAcceleration(double acceleration)
    {
        var (script, rewriter) = Rewriter(acceleration);
        using (script)
        {
            var started = StartedAt.ToUnixTimeMilliseconds();
            long Shifted(long recorded, long start) => started + (long)Math.Round((recorded - start) / acceleration);
            var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

            var timeTable = Item<TimeTableItemModel>(messages[0]);
            Assert.Equal(started, timeTable.Timestamp);
            Assert.Equal(WholeSeconds(Shifted(TimeTableBase + 3_600_000, TimeTableBase)), new DateTimeOffset(timeTable.StartDate!.Value).ToUnixTimeMilliseconds());
            Assert.Equal(DateTimeKind.Utc, timeTable.StartDate.Value.Kind);
            var laterTimeTable = Item<TimeTableItemModel>(messages[4]);
            Assert.Equal(Shifted(TimeTableBase + 2000, TimeTableBase), laterTimeTable.Timestamp);
            Assert.Equal(WholeSeconds(Shifted(TimeTableBase + 3_602_000, TimeTableBase)), new DateTimeOffset(laterTimeTable.StartDate!.Value).ToUnixTimeMilliseconds());
            Assert.Null(Item<TimeTableItemModel>(messages[10]).StartDate);

            Assert.Equal(started, Item<TradingInfoModel>(messages[1]).Timestamp);
            var trading = (TradingInfoModel[])messages[5].Payload;
            Assert.Equal(Shifted(TradingBase + 4000, TradingBase), trading[0].Timestamp);
            Assert.Equal(Shifted(TradingBase + 4100, TradingBase), trading[1].Timestamp);

            var scoreboard = Item<ScoreBoardModel>(messages[2]);
            Assert.Equal(started, scoreboard.Timestamp);
            Assert.Equal(started, scoreboard.Timer.TimeStamp);
            var laterScoreboard = Item<ScoreBoardModel>(messages[6]);
            Assert.Equal(Shifted(ScoreboardBase + 2000, ScoreboardBase), laterScoreboard.Timestamp);
            Assert.Null(laterScoreboard.Timer);

            Assert.Equal(StartedAt.UtcDateTime, Item<IncidentModel>(messages[3]).Date);
            Assert.Equal(DateTimeKind.Utc, Item<IncidentModel>(messages[3]).Date.Kind);
            Assert.Equal(Shifted(TimeTableBase + 2900, TimeTableBase + 900), new DateTimeOffset(Item<IncidentModel>(messages[7]).Date).ToUnixTimeMilliseconds());
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public void Rewrite_MovesEveryMatchOfACaseByTheBaseOfItsChannel_SoOneRecordedStartDateStaysOne(double acceleration)
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(PairScript));
        var rewriter = new PlaybackRewriter(StartedAt, acceleration, new OffsetSequence(), script.Bases);
        var started = StartedAt.ToUnixTimeMilliseconds();
        long Shifted(long recorded, long start) => started + (long)Math.Round((recorded - start) / acceleration);

        var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

        var first = Item<TimeTableItemModel>(messages[0]);
        var deleted = Item<TimeTableItemModel>(messages[3]);
        var second = Item<TimeTableItemModel>(messages[4]);
        Assert.Equal(first.StartDate, second.StartDate);
        Assert.Equal(first.StartDate, deleted.StartDate);
        Assert.Equal(Shifted(TimeTableBase + 99_000, TimeTableBase), second.Timestamp);
        Assert.True(first.Timestamp < deleted.Timestamp && deleted.Timestamp < second.Timestamp);
        Assert.Equal(started, Item<TradingInfoModel>(messages[1]).Timestamp);
        Assert.Equal(Shifted(TradingBase + 99_500, TradingBase), Item<TradingInfoModel>(messages[5]).Timestamp);
        Assert.Equal(StartedAt.UtcDateTime, Item<IncidentModel>(messages[2]).Date);
        Assert.Equal(Shifted(TimeTableBase + 100_000, TimeTableBase + 500), new DateTimeOffset(Item<IncidentModel>(messages[6]).Date).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public void Rewrite_MovesAStartDateByWholeSeconds_SoItKeepsThePartOfASecondItWasRecordedWith(double acceleration)
    {
        // "m1" has a startDate of whole seconds, "m2" one 1.359 s later; the run starts at a part of a second.
        using var script = CaseScript.Parse(JsonDocument.Parse("""
            {
              "script": [
                { "at": 0, "channel": "time_table", "messageType": "time_table", "value": [
                  { "id": "m1", "status": 1, "startDate": "2024-07-03T10:46:40Z", "timestamp": 1720000000000, "msgType": 1 } ] },
                { "at": 1000, "channel": "time_table", "messageType": "time_table", "value": [
                  { "id": "m2", "status": 1, "startDate": "2024-07-03T10:46:41.359Z", "timestamp": 1720000001000, "msgType": 1 } ] }
              ]
            }
            """));
        var startedAt = StartedAt.AddMilliseconds(457);
        var rewriter = new PlaybackRewriter(startedAt, acceleration, new OffsetSequence(), script.Bases);
        var started = startedAt.ToUnixTimeMilliseconds();
        long Planned(long recorded) => started + (long)Math.Round((recorded - TimeTableBase) / acceleration);

        var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

        var whole = Item<TimeTableItemModel>(messages[0]).StartDate!.Value;
        var withPart = Item<TimeTableItemModel>(messages[1]).StartDate!.Value;
        Assert.Equal(WholeSeconds(Planned(TimeTableBase + 3_600_000)), new DateTimeOffset(whole).ToUnixTimeMilliseconds());
        Assert.Equal(WholeSeconds(Planned(TimeTableBase + 3_601_000)) + 359, new DateTimeOffset(withPart).ToUnixTimeMilliseconds());
        Assert.Equal(DateTimeKind.Utc, withPart.Kind);
        Assert.DoesNotContain(".", JsonSerializer.Serialize(whole), StringComparison.Ordinal);
        Assert.EndsWith(".359Z\"", JsonSerializer.Serialize(withPart), StringComparison.Ordinal);
    }

    // Two startDates recorded 200 ms apart, in two seconds: 10:46:40.900 and 10:46:41.100.
    private const string CloseStartsScript = """
        {
          "script": [
            { "at": 0, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m1", "status": 1, "startDate": "2024-07-03T10:46:40.9Z", "timestamp": 1720000000000, "msgType": 1 } ] },
            { "at": 1000, "channel": "time_table", "messageType": "time_table", "value": [
              { "id": "m2", "status": 1, "startDate": "2024-07-03T10:46:41.1Z", "timestamp": 1720000001000, "msgType": 1 } ] }
          ]
        }
        """;

    [Fact]
    public void Rewrite_AtNormalSpeed_MovesEveryStartDateByTheSameWholeSeconds_SoTheirOrderAndDistanceStay()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(CloseStartsScript));
        var startedAt = StartedAt.AddMilliseconds(250);
        var rewriter = new PlaybackRewriter(startedAt, 1, new OffsetSequence(), script.Bases);

        var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

        var first = Item<TimeTableItemModel>(messages[0]).StartDate!.Value;
        var second = Item<TimeTableItemModel>(messages[1]).StartDate!.Value;
        Assert.Equal(TimeSpan.FromMilliseconds(200), second - first);
        Assert.Equal(WholeSeconds(startedAt.ToUnixTimeMilliseconds() + 3_600_000) + 900, new DateTimeOffset(first).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Rewrite_AboveNormalSpeed_KeepsThePartOfASecond_SoTwoCloseStartDatesMayChangeOrderWithinASecond()
    {
        // At 20 the whole seconds, recorded 1 s apart, are 50 ms apart and land on one second.
        using var script = CaseScript.Parse(JsonDocument.Parse(CloseStartsScript));
        var rewriter = new PlaybackRewriter(StartedAt, 20, new OffsetSequence(), script.Bases);

        var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

        var first = Item<TimeTableItemModel>(messages[0]).StartDate!.Value;
        var second = Item<TimeTableItemModel>(messages[1]).StartDate!.Value;
        Assert.Equal(900, first.Millisecond);
        Assert.Equal(100, second.Millisecond);
        Assert.Equal(TimeSpan.FromMilliseconds(800), first - second);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public void Rewrite_GivesDeletedTheNewTimestampOfItsItem_AndAddsNoneToAnItemWithoutOne(double acceleration)
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(PairScript));
        var rewriter = new PlaybackRewriter(StartedAt, acceleration, new OffsetSequence(), script.Bases);

        var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

        var deleted = Item<TimeTableItemModel>(messages[3]);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(deleted.Timestamp).UtcDateTime, deleted.Deleted);
        Assert.Equal(DateTimeKind.Utc, deleted.Deleted!.Value.Kind);
        Assert.Null(Item<TimeTableItemModel>(messages[0]).Deleted);
        Assert.Null(Item<TimeTableItemModel>(messages[4]).Deleted);
    }

    [Fact]
    public void Rewrite_LeavesEveryOtherFieldAsRecorded()
    {
        var (script, rewriter) = Rewriter(20);
        using (script)
        {
            var messages = script.Timeline.Select(rewriter.Rewrite).ToArray();

            var timeTable = Item<TimeTableItemModel>(messages[0]);
            Assert.Equal(6, timeTable.SportId);
            Assert.Equal(1, timeTable.Status);
            Assert.Equal("A vs B", timeTable.Name["en"]);
            Assert.Equal(1, timeTable.MsgType);
            var trading = Item<TradingInfoModel>(messages[1]);
            var outcome = trading.Markets.Single().Outcomes.Single();
            Assert.Equal("mk", trading.Markets.Single().Id);
            Assert.Equal(1.5m, outcome.Price);
            Assert.Equal(1.53, outcome.Prices["decimal"]);
            Assert.Equal("-188", outcome.Prices["american"]);
            var scoreboard = Item<ScoreBoardModel>(messages[2]);
            Assert.Equal(2, scoreboard.Stage);
            Assert.Equal(300, scoreboard.Timer.TimerValue);
            Assert.True(scoreboard.Timer.Enabled);
            var incident = Item<IncidentModel>(messages[3]);
            Assert.Equal(3, incident.Index);
            Assert.Equal("1029", incident.Type);
            var events = (GlobalMessageModel[])messages[8].Payload;
            Assert.Equal(GlobalEventType.BetStateChange, events[0].EventType);
            Assert.Equal(GlobalEventValue.MatchBetStop, events[0].EventValue);
        }
    }

    [Theory]
    [InlineData("""{ "at": 0, "channel": "trading", "messageType": "odds", "value": [] }""", "unsupported messageType 'odds'")]
    [InlineData("""{ "at": 0, "channel": "trading", "messageType": "scoreboard", "value": [] }""", "messageType 'scoreboard' is not sent on channel 'trading'")]
    [InlineData("""{ "at": 0, "channel": "trading", "messageType": "trading", "value": { "id": "m1" } }""", "the value does not deserialize as trading")]
    [InlineData("""{ "at": 0, "channel": "trading", "messageType": "trading", "value": null }""", "the value of a trading entry is null")]
    [InlineData("""{ "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "timestamp": 1, "msgType": 1 } ] }""", "item 0 has no id")]
    [InlineData("""{ "at": 0, "channel": "time_table", "messageType": "time_table", "value": [ { "id": "m1", "timestamp": 1 }, { "id": "m1", "msgType": 1 } ] }""", "item 1 has no timestamp")]
    [InlineData("""{ "at": 0, "channel": "scoreboard", "messageType": "scoreboard", "value": [ { "id": "m1" } ] }""", "item 0 has no timestamp")]
    [InlineData("""{ "at": 0, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "timestamp": 1 } ] }""", "item 0 has no date")]
    public void Rewrite_OfAnEntryThatCannotBePlayed_ThrowsNamingTheCause(string entry, string cause)
    {
        using var script = CaseScript.Parse(JsonDocument.Parse($$"""{ "script": [ {{entry}} ] }"""));
        var rewriter = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases);

        var exception = Assert.Throws<InvalidDataException>(() => rewriter.Rewrite(script.Timeline[0]));

        Assert.StartsWith(cause, exception.Message, StringComparison.Ordinal);
    }

    private static (CaseScript script, PlaybackRewriter rewriter) Rewriter(double acceleration, OffsetSequence offsets = null)
    {
        var script = CaseScript.Parse(JsonDocument.Parse(Script));
        return (script, new PlaybackRewriter(StartedAt, acceleration, offsets ?? new OffsetSequence(), script.Bases));
    }

    private static T Item<T>(PlaybackMessage message) => Assert.Single((T[])message.Payload);

    private static long WholeSeconds(long milliseconds) => (long)Math.Round(milliseconds / 1000d, MidpointRounding.AwayFromZero) * 1000;

    private static IEnumerable<string> Ids(object payload) => payload switch
    {
        TimeTableItemModel[] items => items.Select(item => item.Id),
        TradingInfoModel[] items => items.Select(item => item.Id),
        ScoreBoardModel[] items => items.Select(item => item.Id),
        IncidentModel[] items => items.Select(item => item.Id),
        _ => throw new InvalidOperationException(payload.GetType().Name),
    };
}
