using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.Scoreboards;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;
using Beter.Feed.TestingSandbox.Server.Runs;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>The cut of a snapshot into the <c>OnUpdate</c> events of one connection.</summary>
public class SnapshotBatchesTests
{
    [Theory]
    [InlineData(5, 2, new[] { 2, 2, 1, 0 })]
    [InlineData(5, 1, new[] { 1, 1, 1, 1, 1, 0 })]
    [InlineData(5, 5, new[] { 5, 0 })]
    [InlineData(5, 20, new[] { 5, 0 })]
    [InlineData(5, 0, new[] { 5, 0 })]
    [InlineData(5, -3, new[] { 5, 0 })]
    [InlineData(0, 2, new[] { 0 })]
    [InlineData(0, 0, new[] { 0 })]
    public void Batches_HoldAtMostTheBatchSize_NoneIsEmpty_AndTheEmptyArrayEndsTheSnapshot(int items, int batchSize, int[] sizes)
    {
        var snapshot = Enumerable.Range(0, items).Select(index => (IFeedMessage)new TradingInfoModel { SportId = index }).ToArray();

        var events = SnapshotBatches.Of(ChannelNames.Trading, snapshot, batchSize);

        Assert.Equal(sizes, events.Select(batch => ((TradingInfoModel[])batch.Payload).Length));
        Assert.Equal(Enumerable.Range(0, items), events.SelectMany(batch => (TradingInfoModel[])batch.Payload).Select(item => item.SportId!.Value));
        Assert.All(events, batch => Assert.Equal((ChannelNames.Trading, HubMethods.OnUpdate), (batch.Channel, batch.Method)));
    }

    [Fact]
    public void Batches_CarryTheModelOfTheirChannel()
    {
        Assert.IsType<TimeTableItemModel[]>(SnapshotBatches.Of(ChannelNames.Timetable, [new TimeTableItemModel()], 0)[0].Payload);
        Assert.IsType<TradingInfoModel[]>(SnapshotBatches.Of(ChannelNames.Trading, [new TradingInfoModel()], 0)[0].Payload);
        Assert.IsType<ScoreBoardModel[]>(SnapshotBatches.Of(ChannelNames.Scoreboard, [new ScoreBoardModel()], 0)[0].Payload);
        Assert.IsType<IncidentModel[]>(SnapshotBatches.Of(ChannelNames.Incident, [new IncidentModel()], 0)[0].Payload);
        Assert.IsType<IncidentModel[]>(SnapshotBatches.Of(ChannelNames.Incident, [], 0)[0].Payload);
        Assert.Throws<ArgumentException>(() => SnapshotBatches.Of("odds", [], 0));
    }
}
