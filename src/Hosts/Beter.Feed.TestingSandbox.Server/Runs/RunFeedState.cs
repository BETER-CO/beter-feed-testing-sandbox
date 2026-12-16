#nullable enable

using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Common.Serialization;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.Scoreboards;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The state of the matches of one run, per channel, as the messages sent so far leave it:
/// the latest State of a match on <c>time_table</c>, <c>trading</c> and <c>scoreboard</c>, and
/// every incident of a match on <c>incident</c>. A <c>ConnectionSnapshot</c> is read from it.
/// It is not thread-safe; the gate of the run's key guards it.
/// </summary>
internal sealed class RunFeedState
{
    /// <summary>
    /// The feed delivers nothing for a match this long after its planned <c>startDate</c>;
    /// the connect load of <c>time_table</c> still lists the match.
    /// </summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(5);

    private readonly Dictionary<string, TimeTableItemModel> _timeTable = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TradingInfoModel> _trading = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScoreBoardModel> _scoreboard = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IncidentModel>> _incidents = new(StringComparer.Ordinal);

    /// <summary>Takes one sent message into the state.</summary>
    /// <param name="message">The message, rewritten, as the hub sends it.</param>
    public void Apply(PlaybackMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        switch (message.Payload)
        {
            case TimeTableItemModel[] items:
                Keep(_timeTable, items);
                break;
            case TradingInfoModel[] items:
                Keep(_trading, items);
                break;
            case ScoreBoardModel[] items:
                Keep(_scoreboard, items);
                break;
            case IncidentModel[] items:
                foreach (var item in items.Where(item => item?.Id is not null))
                {
                    Keep(item);
                }

                break;
            case string[] ids when message.Method == HubMethods.OnSubscriptionsRemove:
                foreach (var id in ids.Where(id => id is not null))
                {
                    Remove(message.Channel, id);
                }

                break;
            default:
                break;
        }
    }

    /// <summary>
    /// The items a connection arriving now receives as its <c>ConnectionSnapshot</c> of a
    /// channel: each with <c>msgType</c> 2 and the offset it was last sent with. A match
    /// older than <see cref="Retention"/> on the script clock is listed on <c>time_table</c>
    /// and left out of the other channels.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="now">The moment of the connect.</param>
    /// <param name="acceleration">The run's acceleration, which scales the retention clock.</param>
    /// <returns>The items; no order is promised.</returns>
    public IReadOnlyList<IFeedMessage> Snapshot(string channel, DateTimeOffset now, double acceleration) => channel switch
    {
        ChannelNames.Timetable => [.. _timeTable.Values],
        ChannelNames.Trading => [.. Retained(_trading, now, acceleration).Select(pair => pair.Value)],
        ChannelNames.Scoreboard => [.. Retained(_scoreboard, now, acceleration).Select(pair => pair.Value)],
        ChannelNames.Incident => [.. Retained(_incidents, now, acceleration).SelectMany(pair => pair.Value)],
        _ => [],
    };

    /// <summary>A copy that later changes of the sent item cannot reach, as a snapshot carries it.</summary>
    private static T AsSnapshot<T>(T item)
        where T : class, IFeedMessage
    {
        var copy = JsonHubSerializer.Deserialize<T>(JsonHubSerializer.Serialize(item));
        copy.MsgType = (int)MessageType.ConnectionSnapshot;
        return copy;
    }

    /// <summary>
    /// Keeps the latest State of a match. An item with a lower offset than the kept one is a
    /// snapshot of an older State sent again, and changes nothing.
    /// </summary>
    private static void Keep<T>(Dictionary<string, T> states, T[] items)
        where T : class, IFeedMessage
    {
        foreach (var item in items)
        {
            if (item?.Id is null || (states.TryGetValue(item.Id, out var kept) && item.Offset < kept.Offset))
            {
                continue;
            }

            states[item.Id] = AsSnapshot(item);
        }
    }

    private static bool SameIncident(IncidentModel one, IncidentModel other) =>
        one.Index == other.Index && one.Date == other.Date && string.Equals(one.Type, other.Type, StringComparison.Ordinal);

    /// <summary>
    /// Keeps every incident of a match once: an incident sent again replaces itself, unless
    /// the copy kept has the higher offset.
    /// </summary>
    private void Keep(IncidentModel item)
    {
        if (!_incidents.TryGetValue(item.Id, out var incidents))
        {
            incidents = [];
            _incidents.Add(item.Id, incidents);
        }

        var copy = AsSnapshot(item);
        var at = incidents.FindIndex(kept => SameIncident(kept, copy));
        if (at < 0)
        {
            incidents.Add(copy);
        }
        else if (copy.Offset >= incidents[at].Offset)
        {
            incidents[at] = copy;
        }
    }

    private void Remove(string channel, string id)
    {
        switch (channel)
        {
            case ChannelNames.Timetable:
                _timeTable.Remove(id);
                break;
            case ChannelNames.Trading:
                _trading.Remove(id);
                break;
            case ChannelNames.Scoreboard:
                _scoreboard.Remove(id);
                break;
            case ChannelNames.Incident:
                _incidents.Remove(id);
                break;
            default:
                break;
        }
    }

    private IEnumerable<KeyValuePair<string, T>> Retained<T>(Dictionary<string, T> states, DateTimeOffset now, double acceleration) =>
        states.Where(pair => !Expired(pair.Key, now, acceleration));

    /// <summary>
    /// Whether the planned start of a match lies more than the retention back on the script
    /// clock. A match with no <c>time_table</c> State, or no <c>startDate</c>, never expires.
    /// </summary>
    private bool Expired(string id, DateTimeOffset now, double acceleration)
    {
        if (!_timeTable.TryGetValue(id, out var timeTable) || timeTable.StartDate is not { } startDate)
        {
            return false;
        }

        var planned = new DateTimeOffset(DateTime.SpecifyKind(startDate, DateTimeKind.Utc));
        return (now - planned).TotalMilliseconds * acceleration > Retention.TotalMilliseconds;
    }
}
