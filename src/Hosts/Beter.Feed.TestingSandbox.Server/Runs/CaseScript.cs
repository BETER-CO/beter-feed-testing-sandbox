#nullable enable

using System.Globalization;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Cases;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The script of one case, read for one run: the entries in the order they are sent, and the
/// recorded timestamp each channel starts from. It holds the parsed case file until it is
/// disposed.
/// </summary>
internal sealed class CaseScript : IDisposable
{
    private static readonly string[] Channels = [ChannelNames.Timetable, ChannelNames.Trading, ChannelNames.Scoreboard, ChannelNames.Incident];

    private readonly JsonDocument _document;

    private CaseScript(
        JsonDocument document,
        IReadOnlyList<ScriptEntry> timeline,
        IReadOnlyList<ScriptEntry> waiting,
        IReadOnlyList<InitialChannelState> initialState,
        IReadOnlyDictionary<string, long> bases)
    {
        _document = document;
        Timeline = timeline;
        Waiting = waiting;
        InitialState = initialState;
        Bases = bases;
    }

    /// <summary>
    /// Gets the entries in send order: by <c>at</c>, and by script position for equal
    /// <c>at</c>. A directive that waits for an event in place of an offset is left out.
    /// </summary>
    public IReadOnlyList<ScriptEntry> Timeline { get; }

    /// <summary>
    /// Gets the directives that wait for a snapshot batch in place of an offset, in script
    /// order.
    /// </summary>
    public IReadOnlyList<ScriptEntry> Waiting { get; }

    /// <summary>
    /// Gets the case's state at offset 0, <c>initialState</c>: per match, in file order, the
    /// state of each channel the match carries one for. Empty for a case without one.
    /// </summary>
    public IReadOnlyList<InitialChannelState> InitialState { get; }

    /// <summary>
    /// Gets the recorded timestamp, in Unix milliseconds, of the first item of each channel
    /// in script order, whatever its match: <c>timestamp</c>, or <c>date</c> on incident.
    /// Every match of the case starts from it on that channel. A channel the script never
    /// sends starts from its first <c>initialState</c> item.
    /// </summary>
    public IReadOnlyDictionary<string, long> Bases { get; }

    /// <summary>Reads the script of a case file.</summary>
    /// <param name="entry">The case.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The script.</returns>
    /// <exception cref="InvalidDataException">The case has no file, or the file holds no playable script.</exception>
    public static async Task<CaseScript> LoadAsync(CaseEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var file = entry.OpenFile() ?? throw new InvalidDataException($"Case {entry.CaseId} has no case file.");
        await using (file)
        {
            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(file, cancellationToken: cancellationToken);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"The case file of {entry.CaseId} is not JSON: {exception.Message}", exception);
            }

            return Parse(document);
        }
    }

    /// <summary>Reads the script of a parsed case file, which the script then owns.</summary>
    /// <param name="document">The case file.</param>
    /// <returns>The script.</returns>
    /// <exception cref="InvalidDataException">The file holds no playable script.</exception>
    public static CaseScript Parse(JsonDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("script", out var script)
                || script.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The case file has no script.");
            }

            var entries = script.EnumerateArray().Select(EntryOf).ToArray();
            var timeline = entries.Where(entry => entry.AfterBatch is null).OrderBy(entry => entry.At).ToArray();
            var waiting = entries.Where(entry => entry.AfterBatch is not null).ToArray();
            ThrowIfHoldsOverlap(timeline);
            var initialState = InitialStateOf(document.RootElement);
            var bases = BasesOf(entries);
            foreach (var state in initialState)
            {
                AddBases(bases, state.Channel, state.Items);
            }

            return new CaseScript(document, timeline, waiting, initialState, bases);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _document.Dispose();

    private static ScriptEntry EntryOf(JsonElement entry, int index)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw Defect(index, "the entry is not an object");
        }

        var hasAt = entry.TryGetProperty("at", out var at);
        if (hasAt && (at.ValueKind != JsonValueKind.Number || !at.TryGetInt64(out _) || at.GetInt64() < 0))
        {
            throw Defect(index, "at is not a whole number of milliseconds from 0 up");
        }

        if (entry.TryGetProperty("directive", out var directive))
        {
            return DirectiveOf(entry, index, directive, hasAt ? at.GetInt64() : null);
        }

        if (!hasAt
            || !entry.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.String
            || !entry.TryGetProperty("messageType", out var messageType) || messageType.ValueKind != JsonValueKind.String
            || !entry.TryGetProperty("value", out var value))
        {
            throw Defect(index, "a message entry carries at, channel, messageType and value");
        }

        return new ScriptEntry(index, at.GetInt64(), channel.GetString(), messageType.GetString(), null, value);
    }

    /// <summary>
    /// Reads a directive entry: one of the seven directives, the channels it applies to, and
    /// either <c>at</c> or <c>after</c>, the snapshot batch it waits for. A
    /// <c>connectionHold</c> and a <c>connectionRelease</c> carry <c>at</c> only; so do a
    /// <c>retentionEnd</c> and a <c>recoveryWait</c>, which name no channels.
    /// </summary>
    private static ScriptEntry DirectiveOf(JsonElement entry, int index, JsonElement directive, long? at)
    {
        if (directive.ValueKind != JsonValueKind.String || !Directives.IsKnown(directive.GetString()))
        {
            throw Defect(index, "directive is not connectionDrop, connectionHold, connectionRelease, heartbeatStop, heartbeatResume, retentionEnd or recoveryWait");
        }

        var namesNone = Directives.NamesNoChannels(directive.GetString());
        var hasChannels = entry.TryGetProperty("channels", out var named);
        if (namesNone && hasChannels)
        {
            throw Defect(index, "a retentionEnd and a recoveryWait name no channels");
        }

        if (!namesNone && (!hasChannels || named.ValueKind != JsonValueKind.Array
            || named.GetArrayLength() == 0
            || named.EnumerateArray().Any(channel => channel.ValueKind != JsonValueKind.String || !Channels.Contains(channel.GetString()))))
        {
            throw Defect(index, "a directive names at least one of the channels time_table, trading, scoreboard and incident");
        }

        var hasAfter = entry.TryGetProperty("after", out var after);
        if (hasAfter == at.HasValue)
        {
            throw Defect(index, "a directive carries either at or after");
        }

        if (hasAfter && Directives.TakesAtOnly(directive.GetString()))
        {
            var pair = namesNone ? "a retentionEnd and a recoveryWait" : "a connectionHold and a connectionRelease";
            throw Defect(index, $"{pair} carry at, not after");
        }

        int? batch = null;
        if (hasAfter)
        {
            if (after.ValueKind != JsonValueKind.Object
                || !after.TryGetProperty("event", out var waited) || waited.ValueKind != JsonValueKind.String
                || waited.GetString() != Directives.SnapshotServed
                || !after.TryGetProperty("batch", out var number) || number.ValueKind != JsonValueKind.Number
                || !number.TryGetInt32(out var value) || value < 1)
            {
                throw Defect(index, "after names the event snapshotServed and a batch from 1 up");
            }

            batch = value;
        }

        return new ScriptEntry(index, at ?? 0, null, null, directive.GetString(), default)
        {
            Channels = namesNone ? [] : named.EnumerateArray().Select(channel => channel.GetString()!).Distinct(StringComparer.Ordinal).ToArray(),
            AfterBatch = batch,
        };
    }

    /// <summary>
    /// Reads <c>initialState.matches</c>: every match is an object with a state per channel,
    /// one item or an array of items, as the feed carries them.
    /// </summary>
    private static InitialChannelState[] InitialStateOf(JsonElement root)
    {
        if (!root.TryGetProperty("initialState", out var initialState) || initialState.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (initialState.ValueKind != JsonValueKind.Object
            || !initialState.TryGetProperty("matches", out var matches) || matches.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("initialState: matches is not an array.");
        }

        var states = new List<InitialChannelState>();
        var index = 0;
        foreach (var match in matches.EnumerateArray())
        {
            if (match.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"initialState: match {index} is not an object."));
            }

            foreach (var channel in Channels)
            {
                if (!match.TryGetProperty(channel, out var state) || state.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                var items = state.ValueKind == JsonValueKind.Array ? state.EnumerateArray().ToArray() : [state];
                if (Array.Exists(items, item => item.ValueKind != JsonValueKind.Object))
                {
                    throw new InvalidDataException(string.Create(
                        CultureInfo.InvariantCulture,
                        $"initialState: {channel} of match {index} is not an item or an array of items."));
                }

                states.Add(new InitialChannelState(index, channel, items));
            }

            index++;
        }

        return [.. states];
    }

    private static Dictionary<string, long> BasesOf(IEnumerable<ScriptEntry> inScriptOrder)
    {
        var bases = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in inScriptOrder)
        {
            if (entry.IsDirective || entry.Value.ValueKind != JsonValueKind.Array
                || entry.MessageType is not (ChannelNames.Timetable or ChannelNames.Trading or ChannelNames.Scoreboard or ChannelNames.Incident))
            {
                continue;
            }

            AddBases(bases, entry.MessageType, entry.Value.EnumerateArray());
        }

        return bases;
    }

    private static void AddBases(Dictionary<string, long> bases, string channel, IEnumerable<JsonElement> items)
    {
        if (bases.ContainsKey(channel))
        {
            return;
        }

        foreach (var item in items)
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && RecordedTimeOf(item, channel) is { } recorded)
            {
                bases.Add(channel, recorded);
                return;
            }
        }
    }

    private static long? RecordedTimeOf(JsonElement item, string channel)
    {
        if (channel == ChannelNames.Incident)
        {
            return item.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.ToUnixTimeMilliseconds()
                : null;
        }

        return item.TryGetProperty("timestamp", out var timestamp) && timestamp.ValueKind == JsonValueKind.Number
            && timestamp.TryGetInt64(out var milliseconds)
            ? milliseconds
            : null;
    }

    /// <summary>
    /// A hold keeps the channels it names to itself until it is released on every one of
    /// them: the clock waits for the consumer on all of them at that release, so another hold
    /// that then still refused one of them would leave the run nothing to wait for.
    /// </summary>
    private static void ThrowIfHoldsOverlap(IEnumerable<ScriptEntry> timeline)
    {
        var open = new List<(HashSet<string> named, HashSet<string> held)>();
        foreach (var entry in timeline)
        {
            switch (entry.Directive)
            {
                case Directives.ConnectionHold:
                    if (open.Exists(hold => hold.named.Overlaps(entry.Channels)))
                    {
                        throw Defect(entry.Index, "a connectionHold names a channel of an earlier connectionHold that is not yet released on every channel it names");
                    }

                    open.Add((new HashSet<string>(entry.Channels, StringComparer.Ordinal), new HashSet<string>(entry.Channels, StringComparer.Ordinal)));
                    break;
                case Directives.ConnectionRelease:
                    foreach (var (_, held) in open)
                    {
                        held.ExceptWith(entry.Channels);
                    }

                    open.RemoveAll(hold => hold.held.Count == 0);
                    break;
                default:
                    break;
            }
        }
    }

    private static InvalidDataException Defect(int index, string cause) =>
        new(string.Create(CultureInfo.InvariantCulture, $"script entry {index}: {cause}."));
}
