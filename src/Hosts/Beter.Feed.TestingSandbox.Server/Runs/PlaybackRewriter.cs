#nullable enable

using System.Globalization;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Common.Enums;
using Beter.Feed.TestingSandbox.Common.Serialization;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.GlobalEvents;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.Scoreboards;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The rewrite of one run: it turns one message entry of a case script into what the hubs
/// send. It gives every recorded match id one new GUID for the run, numbers the offsets from
/// the counter of the container, and moves the recorded timestamps onto the run's clock.
/// It does no I/O; the player calls it for one entry at a time, in send order.
/// </summary>
internal sealed class PlaybackRewriter
{
    private readonly long _startedAt;
    private readonly double _acceleration;
    private readonly OffsetSequence _offsets;
    private readonly IReadOnlyDictionary<string, long> _bases;
    private readonly Dictionary<string, string> _matchIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(string matchId, string channel), long> _lastOffsets = new();
    private readonly Dictionary<(string recordedId, string channel, long recordedOffset), long> _byRecordedOffset = new();

    /// <summary>Initializes a new instance of the <see cref="PlaybackRewriter"/> class.</summary>
    /// <param name="startedAt">The instant the run's script clock started.</param>
    /// <param name="acceleration">The run's acceleration.</param>
    /// <param name="offsets">The offset counter of the container.</param>
    /// <param name="bases">The recorded timestamp each channel starts from, <see cref="CaseScript.Bases"/>.</param>
    public PlaybackRewriter(
        DateTimeOffset startedAt,
        double acceleration,
        OffsetSequence offsets,
        IReadOnlyDictionary<string, long> bases)
    {
        _startedAt = startedAt.ToUnixTimeMilliseconds();
        _acceleration = acceleration;
        _offsets = offsets ?? throw new ArgumentNullException(nameof(offsets));
        _bases = bases ?? throw new ArgumentNullException(nameof(bases));
    }

    /// <summary>
    /// Gets or sets the time the script clock of the run has stood still so far, in
    /// milliseconds: every <c>timestamp</c> and incident <c>date</c> rewritten from here is
    /// later by it. A <c>startDate</c> is a planned time and is not: a match keeps one
    /// <c>startDate</c> across the wait.
    /// </summary>
    public long Paused { get; set; }

    /// <summary>Gets the new id of every recorded match id met so far.</summary>
    public IReadOnlyDictionary<string, string> MatchIds => _matchIds;

    /// <summary>Rewrites one message entry.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>What the hub of the entry's channel sends.</returns>
    /// <exception cref="InvalidDataException">The entry cannot be played: its value does not deserialize, or its <c>messageType</c> is not supported.</exception>
    public PlaybackMessage Rewrite(ScriptEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var channel = entry.Channel ?? throw new InvalidDataException("a directive is not a message");
        return entry.MessageType switch
        {
            ChannelNames.Timetable => Update(entry, Read<TimeTableItemModel[]>(entry), TimeTable),
            ChannelNames.Trading => Update(entry, Read<TradingInfoModel[]>(entry), Trading),
            ChannelNames.Scoreboard => Update(entry, Read<ScoreBoardModel[]>(entry), Scoreboard),
            ChannelNames.Incident => Update(entry, Read<IncidentModel[]>(entry), Incident),
            MessageTypes.SystemEvent => SystemEvent(channel, Read<GlobalMessageModel[]>(entry)),
            MessageTypes.SubscriptionsRemoved => SubscriptionsRemoved(channel, Read<SubscriptionsRemovedModel>(entry)),
            _ => throw new InvalidDataException($"unsupported messageType '{entry.MessageType}'"),
        };
    }

    /// <summary>
    /// Rewrites the state of one match on one channel at offset 0 of the case. Every item
    /// takes its offset here, once, and goes out as a <c>BookingSnapshot</c>.
    /// </summary>
    /// <param name="state">The state, from <see cref="CaseScript.InitialState"/>.</param>
    /// <returns>What the hub of the channel sends to the connections open when the clock starts.</returns>
    /// <exception cref="InvalidDataException">An item cannot be played: it does not deserialize, or lacks its id or time.</exception>
    public PlaybackMessage RewriteInitial(InitialChannelState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            return state.Channel switch
            {
                ChannelNames.Timetable => Initial<TimeTableItemModel>(state, TimeTable),
                ChannelNames.Trading => Initial<TradingInfoModel>(state, Trading),
                ChannelNames.Scoreboard => Initial<ScoreBoardModel>(state, Scoreboard),
                ChannelNames.Incident => Initial<IncidentModel>(state, Incident),
                _ => throw new InvalidDataException($"no channel '{state.Channel}'"),
            };
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture, $"initialState, {state.Channel} of match {state.Match}: {exception.Message}"),
                exception);
        }
    }

    private static T Read<T>(ScriptEntry entry)
        where T : class => Read<T>(entry.Value, entry.MessageType!);

    private static T Read<T>(JsonElement value, string kind)
        where T : class
    {
        try
        {
            return JsonHubSerializer.Deserialize<T>(value)
                ?? throw new InvalidDataException($"the value of a {kind} entry is null");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"the value does not deserialize as {kind}: {exception.Message}", exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvalidDataException($"the value does not deserialize as {kind}: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Checks that every item carries an <c>id</c> and the field its time is read from: a
    /// missing one would otherwise read as 0, or as the first instant of the calendar.
    /// </summary>
    private static void RequireFields(IEnumerable<JsonElement> items, string timeField)
    {
        var index = 0;
        foreach (var item in items)
        {
            if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"item {index} has no id"));
            }

            if (!item.TryGetProperty(timeField, out var time) || time.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"item {index} has no {timeField}"));
            }

            index++;
        }
    }

    private static DateTimeOffset AsUtc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());

    private PlaybackMessage Update<T>(ScriptEntry entry, T[] items, Action<T> rewrite)
        where T : class, IFeedMessage
    {
        var channel = entry.Channel!;
        if (channel != entry.MessageType)
        {
            throw new InvalidDataException($"messageType '{entry.MessageType}' is not sent on channel '{channel}'");
        }

        RequireFields(entry.Value.EnumerateArray(), channel == ChannelNames.Incident ? "date" : "timestamp");
        foreach (var item in items)
        {
            if (item is null)
            {
                throw new InvalidDataException("an item of the value is null");
            }

            var recordedId = item.Id;
            rewrite(item);
            item.Id = NewId(recordedId);
            item.Offset = OffsetOf(recordedId, item.Id, channel, item.MsgType, item.Offset);
        }

        return new PlaybackMessage(channel, HubMethods.OnUpdate, items);
    }

    private PlaybackMessage Initial<T>(InitialChannelState state, Action<T> rewrite)
        where T : class, IFeedMessage
    {
        RequireFields(state.Items, state.Channel == ChannelNames.Incident ? "date" : "timestamp");
        var items = state.Items.Select(item => Read<T>(item, state.Channel)).ToArray();
        foreach (var item in items)
        {
            var recordedId = item.Id;
            rewrite(item);
            item.Id = NewId(recordedId);
            item.Offset = OffsetOf(recordedId, item.Id, state.Channel, (int)MessageType.Update, item.Offset);
            item.MsgType = (int)MessageType.BookingSnapshot;
        }

        return new PlaybackMessage(state.Channel, HubMethods.OnUpdate, items);
    }

    private void TimeTable(TimeTableItemModel item)
    {
        var start = Base(ChannelNames.Timetable, item.Timestamp);
        item.Timestamp = Shift(item.Timestamp, start);
        if (item.StartDate is { } startDate)
        {
            item.StartDate = DateTimeOffset.FromUnixTimeMilliseconds(PlannedStart(AsUtc(startDate).ToUnixTimeMilliseconds(), start)).UtcDateTime;
        }

        // The item that carries deleted is the one that reports the deletion.
        if (item.Deleted is not null)
        {
            item.Deleted = DateTimeOffset.FromUnixTimeMilliseconds(item.Timestamp).UtcDateTime;
        }
    }

    private void Trading(TradingInfoModel item) =>
        item.Timestamp = Shift(item.Timestamp, Base(ChannelNames.Trading, item.Timestamp));

    private void Scoreboard(ScoreBoardModel item)
    {
        item.Timestamp = Shift(item.Timestamp, Base(ChannelNames.Scoreboard, item.Timestamp));
        if (item.Timer is { } timer)
        {
            timer.TimeStamp = item.Timestamp;
        }
    }

    private void Incident(IncidentModel item)
    {
        var recorded = AsUtc(item.Date).ToUnixTimeMilliseconds();
        item.Date = DateTimeOffset.FromUnixTimeMilliseconds(Shift(recorded, Base(ChannelNames.Incident, recorded))).UtcDateTime;
    }

    private PlaybackMessage SystemEvent(string channel, GlobalMessageModel[] events)
    {
        foreach (var item in events)
        {
            if (item is null)
            {
                throw new InvalidDataException("an item of the value is null");
            }

            item.Id = NewId(item.Id);
        }

        return new PlaybackMessage(channel, HubMethods.OnSystemEvent, events);
    }

    private PlaybackMessage SubscriptionsRemoved(string channel, SubscriptionsRemovedModel removed)
    {
        var ids = (removed.Ids ?? throw new InvalidDataException("the value carries no ids")).Select(NewId).ToArray();
        return new PlaybackMessage(channel, HubMethods.OnSubscriptionsRemove, ids);
    }

    /// <summary>The new id of a recorded match id; null stays null.</summary>
    private string NewId(string recordedId)
    {
        if (recordedId is null)
        {
            return null!;
        }

        if (!_matchIds.TryGetValue(recordedId, out var id))
        {
            id = Guid.NewGuid().ToString("D");
            _matchIds.Add(recordedId, id);
        }

        return id;
    }

    /// <summary>
    /// An <c>Update</c> takes the next number and keeps it for the match on the channel. Any
    /// other <c>msgType</c> issues no number when it can repeat one: the number an earlier item
    /// of the match on the channel took under the same recorded offset, the same State sent
    /// again, which may be lower than the kept one; else the kept number; else the next one.
    /// </summary>
    private long OffsetOf(string recordedId, string matchId, string channel, int msgType, long recordedOffset)
    {
        var key = (matchId ?? string.Empty, channel);
        var recorded = (recordedId ?? string.Empty, channel, recordedOffset);
        if (msgType != (int)MessageType.Update)
        {
            if (_byRecordedOffset.TryGetValue(recorded, out var sameState))
            {
                return sameState;
            }

            if (_lastOffsets.TryGetValue(key, out var kept))
            {
                _byRecordedOffset[recorded] = kept;
                return kept;
            }
        }

        var next = _offsets.Next();
        _lastOffsets[key] = next;
        _byRecordedOffset[recorded] = next;
        return next;
    }

    private long Base(string channel, long recorded) => _bases.TryGetValue(channel, out var start) ? start : recorded;

    private long Shift(long recorded, long start) => Planned(recorded, start) + Paused;

    private long Planned(long recorded, long start) => _startedAt + (long)Math.Round((recorded - start) / _acceleration);

    /// <summary>
    /// The new time of a recorded <c>startDate</c>: its whole seconds move onto the run
    /// clock and land on a whole second, and the part of a second it was recorded with is
    /// kept. A <c>startDate</c> of whole seconds therefore stays one, whatever the instant
    /// the run started at, and one with a part of a second keeps that part.
    /// </summary>
    private long PlannedStart(long recorded, long start)
    {
        var part = ((recorded % 1000) + 1000) % 1000;
        var seconds = (long)Math.Round(Planned(recorded - part, start) / 1000d, MidpointRounding.AwayFromZero);
        return (seconds * 1000) + part;
    }
}
