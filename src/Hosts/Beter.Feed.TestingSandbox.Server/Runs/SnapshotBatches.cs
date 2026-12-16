#nullable enable

using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.Scoreboards;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>Cuts a snapshot into the <c>OnUpdate</c> events one connection receives.</summary>
internal static class SnapshotBatches
{
    /// <summary>
    /// The events of one snapshot: batches of at most <paramref name="batchSize"/> items, none
    /// empty, then the empty array that ends the snapshot. A size of 0 puts every item in one
    /// batch.
    /// </summary>
    /// <param name="channel">The channel of the connection.</param>
    /// <param name="items">The items of the snapshot.</param>
    /// <param name="batchSize">The connection's <c>snapshotBatchSize</c>; 0 when it sets none.</param>
    /// <returns>The events in send order; the last one carries the empty array.</returns>
    public static IReadOnlyList<PlaybackMessage> Of(string channel, IReadOnlyList<IFeedMessage> items, int batchSize)
    {
        ArgumentNullException.ThrowIfNull(items);
        var size = batchSize > 0 ? batchSize : Math.Max(items.Count, 1);
        var events = items.Chunk(size).Select(batch => Event(channel, batch)).ToList();
        events.Add(Event(channel, []));
        return events;
    }

    private static PlaybackMessage Event(string channel, IFeedMessage[] items)
    {
        object payload = channel switch
        {
            ChannelNames.Timetable => items.Cast<TimeTableItemModel>().ToArray(),
            ChannelNames.Trading => items.Cast<TradingInfoModel>().ToArray(),
            ChannelNames.Scoreboard => items.Cast<ScoreBoardModel>().ToArray(),
            ChannelNames.Incident => items.Cast<IncidentModel>().ToArray(),
            _ => throw new ArgumentException($"No channel '{channel}'.", nameof(channel)),
        };
        return new PlaybackMessage(channel, HubMethods.OnUpdate, payload);
    }
}
