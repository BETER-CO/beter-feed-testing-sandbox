using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Server.Runs;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The state a run keeps, and the snapshot built from it for a connect at any time of the
/// script. In the case below the sportId of an initial item is 100 and up, and of a script
/// item the script index of its entry.
/// </summary>
public class RunFeedStateTests
{
    // 2024-07-03T09:46:40.000Z is 1720000000000.
    private const string Case = """
        {
          "initialState": { "matches": [ {
            "time_table": { "id": "m1", "sportId": 100, "status": 2, "startDate": "2024-07-03T09:46:40Z", "timestamp": 1720000000000, "msgType": 1, "offset": 60, "name": { "en": "A vs B" } },
            "trading": { "id": "m1", "sportId": 101, "markets": [ { "id": "mk", "outcomes": [ { "id": "o", "price": 1.5, "prices": { "decimal": 1.53, "american": "-188" } } ] } ], "timestamp": 1720000000100, "msgType": 1, "offset": 61 },
            "scoreboard": { "id": "m1", "sportId": 102, "stage": 2, "timer": { "timeStamp": 5, "timerValue": 300, "enabled": true }, "timestamp": 1720000000200, "msgType": 1, "offset": 62 },
            "incident": [
              { "id": "m1", "sportId": 103, "index": 1, "type": "1029", "date": "2024-07-03T09:46:40.300Z", "msgType": 1, "offset": 63 },
              { "id": "m1", "sportId": 104, "index": 2, "type": "1", "date": "2024-07-03T09:46:40.400Z", "msgType": 1, "offset": 64 } ]
          } ] },
          "script": [
            { "at": 1000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 0, "markets": [], "timestamp": 1720000001100, "msgType": 1, "offset": 70 } ] },
            { "at": 2000, "channel": "scoreboard", "messageType": "scoreboard", "value": [ { "id": "m1", "sportId": 1, "stage": 3, "timestamp": 1720000002200, "msgType": 1, "offset": 71 } ] },
            { "at": 3000, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "sportId": 2, "index": 3, "type": "2", "date": "2024-07-03T09:46:43.300Z", "msgType": 1, "offset": 72 } ] },
            { "at": 4000, "channel": "time_table", "messageType": "time_table", "value": [ { "id": "m1", "sportId": 3, "status": 3, "startDate": "2024-07-03T09:46:40Z", "timestamp": 1720000004000, "msgType": 1, "offset": 73 } ] },
            { "at": 5000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m2", "sportId": 4, "markets": [], "timestamp": 1720000005100, "msgType": 1, "offset": 74 } ] },
            { "at": 6000, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "sportId": 5, "index": 2, "type": "1", "date": "2024-07-03T09:46:40.400Z", "msgType": 5, "offset": 64 } ] },
            { "at": 7000, "channel": "trading", "messageType": "subscriptions_removed", "value": { "ids": ["m1"] } }
          ]
        }
        """;

    private static readonly DateTimeOffset StartedAt = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    public static TheoryData<long, string, int[]> SnapshotAtAnyConnectTime => new()
    {
        // Before the first entry: the initial state.
        { 0, ChannelNames.Timetable, [100] },
        { 0, ChannelNames.Trading, [101] },
        { 0, ChannelNames.Scoreboard, [102] },
        { 0, ChannelNames.Incident, [103, 104] },

        // Mid-run: the latest State of the match, and every incident so far.
        { 1000, ChannelNames.Trading, [0] },
        { 1000, ChannelNames.Scoreboard, [102] },
        { 2500, ChannelNames.Scoreboard, [1] },
        { 2500, ChannelNames.Incident, [103, 104] },
        { 3000, ChannelNames.Incident, [103, 104, 2] },
        { 3999, ChannelNames.Timetable, [100] },
        { 4000, ChannelNames.Timetable, [3] },

        // A second match joins; an incident sent again replaces itself; an unbooked match leaves its channel only.
        { 5000, ChannelNames.Trading, [0, 4] },
        { 6000, ChannelNames.Incident, [103, 5, 2] },
        { 7000, ChannelNames.Trading, [4] },
        { 7000, ChannelNames.Scoreboard, [1] },
        { 7000, ChannelNames.Timetable, [3] },
    };

    [Theory]
    [MemberData(nameof(SnapshotAtAnyConnectTime))]
    public void Snapshot_IsTheStateTheMessagesSentSoFarLeave_AsMsgType2_WithTheOffsetsTheyWereSentWith(long connectAt, string channel, int[] sportIds)
    {
        var (state, sent) = Play(Case, connectAt);

        var snapshot = state.Snapshot(channel, StartedAt + TimeSpan.FromMilliseconds(connectAt), acceleration: 1);

        Assert.Equal(sportIds, snapshot.Select(item => item.SportId!.Value));
        Assert.All(snapshot, item => Assert.Equal((int)MessageType.ConnectionSnapshot, item.MsgType));
        Assert.All(snapshot, item => Assert.Equal(sent[item.SportId!.Value].Offset, item.Offset));
        Assert.All(snapshot, item => Assert.Equal(sent[item.SportId!.Value].Id, item.Id));
    }

    [Fact]
    public void Snapshot_ItemEqualsTheItemSent_ButForItsMsgType()
    {
        var (state, sent) = Play(Case, 0);

        var item = Assert.Single(state.Snapshot(ChannelNames.Trading, StartedAt, acceleration: 1));

        sent[101].MsgType = (int)MessageType.ConnectionSnapshot;
        Assert.Equal(JsonSerializer.Serialize<object>(sent[101]), JsonSerializer.Serialize<object>(item));
    }

    [Fact]
    public void State_IsNotMovedBack_ByASnapshotOfAnOlderStateSentAgain()
    {
        const string script = """
            { "script": [
              { "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 0, "timestamp": 1720000000100, "msgType": 1, "offset": 10 } ] },
              { "at": 1000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 1, "timestamp": 1720000001100, "msgType": 1, "offset": 11 } ] },
              { "at": 2000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 2, "timestamp": 1720000000100, "msgType": 5, "offset": 10 } ] }
            ] }
            """;
        var (state, sent) = Play(script, 2000);

        var item = Assert.Single(state.Snapshot(ChannelNames.Trading, StartedAt, acceleration: 1));

        Assert.Equal(sent[0].Offset, sent[2].Offset);
        Assert.True(sent[2].Offset < sent[1].Offset);
        Assert.Equal((1, sent[1].Offset), (item.SportId!.Value, item.Offset));
    }

    [Fact]
    public void State_KeepsTheNewerCopyOfAnIncident_WhenAnOlderCopyIsSentAgain()
    {
        const string script = """
            { "script": [
              { "at": 0, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "sportId": 0, "index": 1, "type": "1", "date": "2024-07-03T09:46:40.400Z", "msgType": 1, "offset": 10 } ] },
              { "at": 1000, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "sportId": 1, "index": 1, "type": "1", "date": "2024-07-03T09:46:40.400Z", "msgType": 1, "offset": 12 } ] },
              { "at": 2000, "channel": "incident", "messageType": "incident", "value": [ { "id": "m1", "sportId": 2, "index": 1, "type": "1", "date": "2024-07-03T09:46:40.400Z", "msgType": 5, "offset": 10 } ] }
            ] }
            """;
        var (state, sent) = Play(script, 2000);

        var item = Assert.Single(state.Snapshot(ChannelNames.Incident, StartedAt, acceleration: 1));

        Assert.Equal(sent[0].Offset, sent[2].Offset);
        Assert.Equal((1, sent[1].Offset), (item.SportId!.Value, item.Offset));
    }

    [Fact]
    public void ScriptedSnapshot_SentAgain_RepeatsTheOffsetItTookTheFirstTime()
    {
        // The snapshot of recorded offset 11 has no earlier item to repeat, so it takes the kept
        // number; sent again after a fresher Update, it takes that number, not the kept one.
        const string script = """
            { "script": [
              { "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 0, "timestamp": 1720000000100, "msgType": 1, "offset": 10 } ] },
              { "at": 1000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 1, "timestamp": 1720000001100, "msgType": 5, "offset": 11 } ] },
              { "at": 2000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 2, "timestamp": 1720000002100, "msgType": 1, "offset": 12 } ] },
              { "at": 3000, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 3, "timestamp": 1720000001100, "msgType": 5, "offset": 11 } ] }
            ] }
            """;
        var (_, sent) = Play(script, 3000);

        Assert.Equal(new long[] { 1, 1, 2, 1 }, Enumerable.Range(0, 4).Select(sportId => sent[sportId].Offset));
    }

    [Theory]
    [InlineData("2024-07-03T05:46:44Z", 1, 0, true)] // planned start 4 h before the clock started
    [InlineData("2024-07-03T04:46:44Z", 1, 0, true)] // exactly 5 h
    [InlineData("2024-07-03T03:46:44Z", 1, 0, false)] // 6 h
    [InlineData("2024-07-03T03:46:44Z", 20, 0, false)] // 6 h of script clock, 18 min of real time
    [InlineData("2024-07-03T05:46:44Z", 20, 180_001, false)] // 4 h at the start, and 3 min of real time are 1 h more
    [InlineData("2024-07-03T05:46:44Z", 20, 179_000, true)]
    [InlineData("2024-07-03T05:46:44Z", 1, 3_600_001, false)]
    public void Snapshot_ListsAMatchPastTheRetentionOnTimeTableOnly(string startDate, double acceleration, long connectAfter, bool retained)
    {
        // The time_table base of the match is its script item, recorded at 09:46:44.
        var aged = Case.Replace("\"startDate\": \"2024-07-03T09:46:40Z\"", $"\"startDate\": \"{startDate}\"", StringComparison.Ordinal);
        var (state, _) = Play(aged, 0, acceleration);
        var now = StartedAt + TimeSpan.FromMilliseconds(connectAfter);

        Assert.Single(state.Snapshot(ChannelNames.Timetable, now, acceleration));
        Assert.Equal(retained ? 1 : 0, state.Snapshot(ChannelNames.Trading, now, acceleration).Count);
        Assert.Equal(retained ? 1 : 0, state.Snapshot(ChannelNames.Scoreboard, now, acceleration).Count);
        Assert.Equal(retained ? 2 : 0, state.Snapshot(ChannelNames.Incident, now, acceleration).Count);
    }

    [Fact]
    public void EndRetention_LeavesTheMatchesHeldOnTimeTableOnly_AlsoAfterALaterState_AndNoMatchThatEntersAfterIt()
    {
        var (state, _) = Play(Case, 0);
        state.EndRetention();
        var first = Assert.Single(state.MatchIds);

        state.Apply(TradingOf(first, offset: 50));
        state.Apply(TradingOf("m2", offset: 51));

        Assert.Equal(first, Assert.Single(state.Snapshot(ChannelNames.Timetable, StartedAt, acceleration: 1)).Id);
        Assert.Equal("m2", Assert.Single(state.Snapshot(ChannelNames.Trading, StartedAt, acceleration: 1)).Id);
        Assert.Empty(state.Snapshot(ChannelNames.Scoreboard, StartedAt, acceleration: 1));
        Assert.Empty(state.Snapshot(ChannelNames.Incident, StartedAt, acceleration: 1));
        Assert.Equal(new[] { first, "m2" }, state.MatchIds);
    }

    [Fact]
    public void MatchIds_AreInTheOrderTheMatchesEnteredTheState_WhateverTheirIdsAndChannels()
    {
        var state = new RunFeedState();
        state.Apply(TradingOf("z", offset: 1));
        state.Apply(new PlaybackMessage(ChannelNames.Timetable, HubMethods.OnUpdate, new[] { new TimeTableItemModel { Id = "b", MsgType = 1, Offset = 2 } }));
        state.Apply(TradingOf("a", offset: 3));
        state.Apply(new PlaybackMessage(ChannelNames.Timetable, HubMethods.OnUpdate, new[] { new TimeTableItemModel { Id = "z", MsgType = 1, Offset = 4 } }));
        Assert.Equal("z,b,a", string.Join(',', state.MatchIds));

        // A match that left the state on one channel only keeps its place; one that left it whole enters it again, last.
        state.Apply(RemovalOf(ChannelNames.Trading, "z"));
        state.Apply(RemovalOf(ChannelNames.Timetable, "b"));
        state.Apply(TradingOf("c", offset: 5));
        state.Apply(TradingOf("b", offset: 6));

        Assert.Equal("z,a,c,b", string.Join(',', state.MatchIds));
    }

    [Fact]
    public void EndRetention_IsOver_ForAMatchThatLeftTheStateAndEntersItAgain()
    {
        var state = new RunFeedState();
        state.Apply(TradingOf("m2", offset: 1));
        state.EndRetention();
        state.Apply(RemovalOf(ChannelNames.Trading, "m2"));
        Assert.Empty(state.MatchIds);

        state.Apply(TradingOf("m2", offset: 2));

        Assert.Single(state.Snapshot(ChannelNames.Trading, StartedAt, acceleration: 1));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(false, 30)]
    public void Recovery_IsTheKeptStateOfTheMatch_AsMsgType5_WhateverTheRetention_AndChangesNoSnapshot(bool ended, int connectAfterHours)
    {
        var (state, sent) = Play(Case, 6000);
        if (ended)
        {
            state.EndRetention();
        }

        var now = StartedAt + TimeSpan.FromHours(connectAfterHours);
        var before = Snapshots();

        var recovery = state.Recovery(sent[100].Id);

        Assert.Equal(FeedConsumer.Channels, recovery.Select(message => message.Message.Channel));
        var items = recovery.SelectMany(message => (IFeedMessage[])message.Message.Payload).ToArray();
        Assert.Equal("3,0,1,103,5,2", string.Join(',', items.Select(item => item.SportId!.Value)));
        Assert.Equal(before, Snapshots());

        // Each item equals the item last sent in every field but its msgType: offset, times and incident dates included.
        Assert.All(items, item =>
        {
            var last = sent[item.SportId!.Value];
            last.MsgType = (int)MessageType.RecoverySnapshot;
            Assert.Equal(JsonSerializer.Serialize<object>(last), JsonSerializer.Serialize<object>(item));
        });
        Assert.Empty(state.Recovery("no-such-match"));

        string Snapshots() => string.Join('|', FeedConsumer.Channels
            .SelectMany(channel => state.Snapshot(channel, now, acceleration: 1))
            .Select(item => JsonSerializer.Serialize<object>(item)));
    }

    [Fact]
    public void Snapshot_OfAMatchWithoutATimeTableState_IsNeverCutByTheRetention()
    {
        const string script = """
            { "script": [ { "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "m1", "sportId": 0, "timestamp": 1720000000100, "msgType": 1, "offset": 10 } ] } ] }
            """;
        var (state, _) = Play(script, 0);

        Assert.Single(state.Snapshot(ChannelNames.Trading, StartedAt + TimeSpan.FromDays(2), acceleration: 20));
        Assert.Empty(state.Snapshot(ChannelNames.Timetable, StartedAt, acceleration: 1));
        Assert.Empty(state.Snapshot("odds", StartedAt, acceleration: 1));
    }

    [Fact]
    public void InitialState_TakesItsTimestampsFromTheBaseOfTheScript_SoItLiesBeforeTheStart()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(Case));
        var rewriter = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases);

        var initial = script.InitialState.Select(rewriter.RewriteInitial).ToArray();

        // trading: the script's first item is the base, 1 s after the initial State.
        var trading = Assert.Single((Models.TradingInfos.TradingInfoModel[])initial[1].Payload);
        Assert.Equal(StartedAt.ToUnixTimeMilliseconds() - 1000, trading.Timestamp);

        // time_table: the planned start keeps its distance to the State's timestamp.
        var timeTable = Assert.Single((TimeTableItemModel[])initial[0].Payload);
        Assert.Equal(StartedAt.UtcDateTime - TimeSpan.FromSeconds(4), timeTable.StartDate!.Value);
        Assert.Equal(new[] { ChannelNames.Timetable, ChannelNames.Trading, ChannelNames.Scoreboard, ChannelNames.Incident }, initial.Select(message => message.Channel));
    }

    [Fact]
    public void InitialState_TakesItsOffsetsOnce_AndGoesOutAsBookingSnapshot()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(Case));
        var offsets = new OffsetSequence();
        offsets.Next();
        var rewriter = new PlaybackRewriter(StartedAt, 1, offsets, script.Bases);

        var items = script.InitialState.Select(rewriter.RewriteInitial).SelectMany(message => (IFeedMessage[])message.Payload).ToArray();

        Assert.Equal(new long[] { 2, 3, 4, 5, 6 }, items.Select(item => item.Offset));
        Assert.All(items, item => Assert.Equal((int)MessageType.BookingSnapshot, item.MsgType));
        Assert.Single(items.Select(item => item.Id).Distinct());
        Assert.Equal(7, offsets.Next());
    }

    [Theory]
    [InlineData("""{ "script": [], "initialState": { "matches": {} } }""", "initialState: matches is not an array.")]
    [InlineData("""{ "script": [], "initialState": { "matches": [ 4 ] } }""", "initialState: match 0 is not an object.")]
    [InlineData("""{ "script": [], "initialState": { "matches": [ { "trading": [ 4 ] } ] } }""", "initialState: trading of match 0 is not an item or an array of items.")]
    public void InitialState_ThatIsNotMatchesOfItems_IsRefused(string file, string error)
    {
        Assert.Equal(error, Assert.Throws<InvalidDataException>(() => CaseScript.Parse(JsonDocument.Parse(file))).Message);
    }

    [Fact]
    public void InitialState_ItemWithoutItsTime_IsRefusedNamingItsPlace()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse("""{ "script": [], "initialState": { "matches": [ { "trading": { "id": "m1" } } ] } }"""));
        var rewriter = new PlaybackRewriter(StartedAt, 1, new OffsetSequence(), script.Bases);

        var defect = Assert.Throws<InvalidDataException>(() => rewriter.RewriteInitial(script.InitialState[0]));

        Assert.Equal("initialState, trading of match 0: item 0 has no timestamp", defect.Message);
    }

    [Fact]
    public void Case_WithoutInitialState_HasNone()
    {
        using var script = CaseScript.Parse(JsonDocument.Parse("""{ "script": [], "initialState": null }"""));

        Assert.Empty(script.InitialState);
    }

    private static PlaybackMessage RemovalOf(string channel, string id) =>
        new(channel, HubMethods.OnSubscriptionsRemove, new[] { id });

    private static PlaybackMessage TradingOf(string id, long offset) => new(
        ChannelNames.Trading,
        HubMethods.OnUpdate,
        new[] { new Models.TradingInfos.TradingInfoModel { Id = id, MsgType = 1, Offset = offset } });

    /// <summary>
    /// Plays the initial state and every entry due at the connect time into a state, and
    /// returns the items sent by sportId.
    /// </summary>
    private static (RunFeedState state, Dictionary<int, IFeedMessage> sent) Play(string file, long connectAt, double acceleration = 1)
    {
        using var script = CaseScript.Parse(JsonDocument.Parse(file));
        var rewriter = new PlaybackRewriter(StartedAt, acceleration, new OffsetSequence(), script.Bases);
        var state = new RunFeedState();
        var sent = new Dictionary<int, IFeedMessage>();
        var messages = script.InitialState.Select(rewriter.RewriteInitial)
            .Concat(script.Timeline.Where(entry => entry.At <= connectAt).Select(rewriter.Rewrite));
        foreach (var message in messages)
        {
            state.Apply(message);
            if (message.Payload is IFeedMessage[] items)
            {
                foreach (var item in items)
                {
                    sent[item.SportId!.Value] = item;
                }
            }
        }

        return (state, sent);
    }
}
