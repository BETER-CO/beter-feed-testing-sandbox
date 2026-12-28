#nullable enable

using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.Incidents;
using Beter.Feed.TestingSandbox.Models.TimeTableItems;
using Beter.Feed.TestingSandbox.Models.TradingInfos;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The output of one run, <c>schemas/run-output/v1</c>: the manifest <c>run.json</c>, the
/// transcript <c>messages.jsonl</c> and the timeline <c>events.jsonl</c> in the run's
/// directory, and the figures of the manifest's <c>summary</c>. The terminal event of the
/// run seals the output: nothing is written and no figure moves afterwards. An output
/// without a directory keeps the figures and writes no file. A file that cannot be written
/// ends the writing and is reported as <see cref="Fault"/>; it never throws.
/// </summary>
internal sealed class RunOutput : IDisposable
{
    /// <summary>The file name of the manifest.</summary>
    public const string ManifestFile = "run.json";

    /// <summary>The file name of the transcript.</summary>
    public const string MessagesFile = "messages.jsonl";

    /// <summary>The file name of the timeline.</summary>
    public const string EventsFile = "events.jsonl";

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private const byte LineEnd = 0x0A;

    private static readonly string[] ChannelOrder =
        [ChannelNames.Timetable, ChannelNames.Trading, ChannelNames.Scoreboard, ChannelNames.Incident];

    /// <summary>The outcome statuses of the feed in the order they decide the status of a market.</summary>
    private static readonly (int status, string word)[] MarketStatuses = [(1, "Opened"), (3, "Resulted"), (2, "Removed")];

    private static readonly JsonSerializerOptions ManifestOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonWriterOptions LineOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object _sync = new();
    private readonly string? _directory;
    private readonly JsonSerializerOptions _payload;
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private readonly Dictionary<string, bool> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChannelFigures> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MatchFigures> _matchesById = new(StringComparer.Ordinal);
    private readonly List<MatchFigures> _matches = [];
    private readonly Dictionary<string, int> _snapshots = new(StringComparer.Ordinal);
    private FileStream? _messages;
    private FileStream? _events;
    private long _messageSeq;
    private long _eventSeq;
    private long _messagesLength;
    private long _eventsLength;
    private bool _sealed;
    private bool _deleted;
    private string? _fault;

    /// <summary>Initializes a new instance of the <see cref="RunOutput"/> class.</summary>
    /// <param name="directory">The run's directory, created here with its two empty line files; null to write no file.</param>
    /// <param name="payload">The serializer options of the JSON hub protocol: the payload of a transcript line is the message as that protocol sends it.</param>
    public RunOutput(string? directory, JsonSerializerOptions? payload = null)
    {
        _directory = directory;
        _payload = payload ?? new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        if (directory is null)
        {
            return;
        }

        try
        {
            System.IO.Directory.CreateDirectory(directory);
            _messages = Append(Path.Combine(directory, MessagesFile));
            _events = Append(Path.Combine(directory, EventsFile));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Break(exception);
        }
    }

    /// <summary>Gets the run's directory; null for an output that writes no file.</summary>
    public string? Directory => _directory;

    /// <summary>Gets what stopped the output from being written; null while it is written.</summary>
    public string? Fault
    {
        get
        {
            lock (_sync)
            {
                return _fault;
            }
        }
    }

    /// <summary>Gets a value indicating whether the run's directory was removed: its files are no longer read.</summary>
    public bool IsDeleted
    {
        get
        {
            lock (_sync)
            {
                return _deleted;
            }
        }
    }

    /// <summary>An instant as the output writes it: ISO 8601, UTC, millisecond precision.</summary>
    /// <param name="instant">The instant.</param>
    /// <returns>The text.</returns>
    public static string Timestamp(DateTimeOffset instant) =>
        instant.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>The bytes of a manifest, as <c>run.json</c> holds them and the run operation returns them.</summary>
    /// <param name="manifest">The manifest.</param>
    /// <returns>The UTF-8 JSON.</returns>
    public static byte[] ManifestBytes(JsonObject manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestOptions);

    /// <summary>
    /// The status of a market, from its outcomes; the feed gives a market no status of its
    /// own. <c>Opened</c> when an outcome is open, otherwise <c>Resulted</c> when one is
    /// resulted, otherwise <c>Removed</c> when one is removed, otherwise <c>Undefined</c>.
    /// </summary>
    /// <param name="market">The market.</param>
    /// <returns>The status word.</returns>
    public static string StatusOf(MarketModel market)
    {
        ArgumentNullException.ThrowIfNull(market);
        var statuses = (market.Outcomes ?? []).Where(outcome => outcome is not null).Select(outcome => outcome.Status ?? 0).ToHashSet();
        foreach (var (status, word) in MarketStatuses)
        {
            if (statuses.Contains(status))
            {
                return word;
            }
        }

        return "Undefined";
    }

    /// <summary>
    /// Writes <c>run.json</c>, whole: a reader of the directory never finds half a manifest.
    /// A manifest another process holds open on a file system that then refuses its
    /// replacement keeps its earlier content, and the next rewrite replaces it.
    /// </summary>
    /// <param name="manifest">The manifest.</param>
    /// <param name="last">True for the manifest of the terminal status, which no later rewrite follows: the replacement is waited for longer.</param>
    public void WriteManifest(JsonObject manifest, bool last = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        lock (_sync)
        {
            if (_directory is null || _fault is not null)
            {
                return;
            }

            try
            {
                var path = Path.Combine(_directory, ManifestFile);
                var draft = path + ".tmp";
                File.WriteAllBytes(draft, ManifestBytes(manifest));
                if (!Replace(draft, path, last ? 20 : 3))
                {
                    File.Delete(draft);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Break(exception);
            }
        }
    }

    /// <summary>The script clock of the run started: <c>runStarted</c>.</summary>
    /// <param name="at">The instant.</param>
    public void Started(DateTimeOffset at)
    {
        lock (_sync)
        {
            Event(at, "runStarted", null);
        }
    }

    /// <summary>
    /// The run reached a terminal status: <c>runCompleted</c>, <c>runStopped</c> or
    /// <c>runFailed</c>, the last line of the timeline. The output is sealed.
    /// </summary>
    /// <param name="status">The terminal status, <see cref="RunStatus"/>.</param>
    /// <param name="at">The instant.</param>
    public void Finished(string status, DateTimeOffset at)
    {
        lock (_sync)
        {
            var kind = status switch
            {
                RunStatus.Completed => "runCompleted",
                RunStatus.Stopped => "runStopped",
                _ => "runFailed",
            };
            Event(at, kind, null);
            _sealed = true;
            Close();
        }
    }

    /// <summary>
    /// A directive fired: <c>directiveFired</c>, and for a heartbeat stop or resume the
    /// <c>heartbeatStopped</c> or <c>heartbeatResumed</c> line after it, for a connection hold
    /// or release the <c>connectionHeld</c> or <c>connectionReleased</c> line, with the
    /// channels and the script index of the directive. A retention end and a recovery wait
    /// name no channels: their <c>retentionEnded</c> or <c>recoveryWaiting</c> line has the
    /// script index alone.
    /// </summary>
    /// <param name="directive">The directive entry.</param>
    /// <param name="at">The instant it fired.</param>
    public void Directive(ScriptEntry directive, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(directive);
        lock (_sync)
        {
            Event(at, "directiveFired", writer =>
            {
                writer.WriteString("directive", directive.Directive);
                writer.WriteNumber("scriptIndex", directive.Index);
                WriteChannels(writer, directive.Channels);
            });
            var effect = directive.Directive switch
            {
                Directives.HeartbeatStop => "heartbeatStopped",
                Directives.HeartbeatResume => "heartbeatResumed",
                Directives.ConnectionHold => "connectionHeld",
                Directives.ConnectionRelease => "connectionReleased",
                Directives.RetentionEnd => "retentionEnded",
                Directives.RecoveryWait => "recoveryWaiting",
                _ => null,
            };
            if (effect is not null)
            {
                Event(at, effect, writer =>
                {
                    if (!Directives.NamesNoChannels(directive.Directive))
                    {
                        WriteChannels(writer, directive.Channels);
                    }

                    writer.WriteNumber("scriptIndex", directive.Index);
                });
            }
        }
    }

    /// <summary>A recovery request for a match of the run is being served: <c>recoveryRequested</c>.</summary>
    /// <param name="matchId">The match, by its id as sent.</param>
    /// <param name="at">The instant.</param>
    public void RecoveryRequested(string matchId, DateTimeOffset at)
    {
        lock (_sync)
        {
            Event(at, "recoveryRequested", writer => writer.WriteString("matchId", matchId));
        }
    }

    /// <summary>
    /// Hub connections are bound to the run: <c>connected</c> for each one the timeline does
    /// not name yet.
    /// </summary>
    /// <param name="connections">The connections.</param>
    /// <param name="at">The instant.</param>
    public void Connected(IEnumerable<RunConnection> connections, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(connections);
        lock (_sync)
        {
            foreach (var connection in connections)
            {
                Connect(connection, at);
            }
        }
    }

    /// <summary>A hub connection the timeline names is closed: <c>disconnected</c>.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <param name="by">Who ended it: <c>client</c>, <c>server</c> or <c>shutdown</c>.</param>
    /// <param name="at">The instant.</param>
    public void Disconnected(string connectionId, string by, DateTimeOffset at)
    {
        lock (_sync)
        {
            if (_sealed || !_connections.TryGetValue(connectionId, out var open) || !open)
            {
                return;
            }

            _connections[connectionId] = false;
            Event(at, "disconnected", writer =>
            {
                writer.WriteString("connectionId", connectionId);
                writer.WriteString("by", by);
            });
        }
    }

    /// <summary>
    /// The run played a message, to whoever is connected: the figures of its matches take it.
    /// A message whose offset is lower than the one a figure holds changes nothing, as in the
    /// state a snapshot is built from.
    /// </summary>
    /// <param name="message">The message, after the playback rewrite.</param>
    public void Played(PlaybackMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Method != HubMethods.OnUpdate || message.Payload is not IFeedMessage[] items)
        {
            return;
        }

        lock (_sync)
        {
            if (_sealed)
            {
                return;
            }

            foreach (var item in items.Where(item => item?.Id is not null))
            {
                MatchOf(item.Id).Take(item);
            }
        }
    }

    /// <summary>
    /// The run sent a message to the connections of its key: one transcript line per item per
    /// connection on the message's channel, and <c>snapshotServed</c> per connection for the
    /// items a script sends as a snapshot (<c>msgType</c> 2, 3 or 5). A system event and a
    /// subscription removal are no feed message and leave no line.
    /// </summary>
    /// <param name="at">The instant of the send.</param>
    /// <param name="bound">The connections of the key that receive its messages, on every channel.</param>
    /// <param name="scriptIndex">The script entry the message came from; null for the case's initial state.</param>
    /// <param name="message">The message as sent.</param>
    public void Sent(DateTimeOffset at, IReadOnlyCollection<RunConnection> bound, int? scriptIndex, PlaybackMessage message) =>
        WriteSent(at, bound, _ => scriptIndex, message);

    /// <summary>
    /// The run sent the state of a match a consumer asked for: the lines <see cref="Sent"/>
    /// writes, each item with the script entry whose State it carries.
    /// </summary>
    /// <param name="at">The instant of the send.</param>
    /// <param name="bound">The connections of the key that receive its messages, on every channel.</param>
    /// <param name="recovery">The message as sent, with the script entries of its items.</param>
    public void SentInRecovery(DateTimeOffset at, IReadOnlyCollection<RunConnection> bound, RecoveryMessage recovery)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        WriteSent(at, bound, item => recovery.ScriptIndexes[item], recovery.Message);
    }

    /// <summary>The run sent one item of a connection's snapshot: one transcript line.</summary>
    /// <param name="at">The instant of the send.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="scriptIndex">The script entry whose state the item reflects; null for the case's initial state.</param>
    /// <param name="item">The item as sent.</param>
    public void SentInSnapshot(DateTimeOffset at, RunConnection connection, int? scriptIndex, IFeedMessage item)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(item);
        lock (_sync)
        {
            if (_sealed)
            {
                return;
            }

            Connect(connection, at);
            if (!_connections.GetValueOrDefault(connection.ConnectionId))
            {
                return;
            }

            Offset(connection.Channel, item);
            Line(at, connection.ConnectionId, connection.Channel, scriptIndex, item, Payload(item));
        }
    }

    /// <summary>A connection received its whole snapshot: <c>snapshotServed</c>, <c>ConnectionSnapshot</c>.</summary>
    /// <param name="at">The instant.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="batches">The events that carried items of the run.</param>
    /// <param name="messages">The items of the run.</param>
    public void SnapshotServed(DateTimeOffset at, RunConnection connection, int batches, int messages)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (_sealed)
            {
                return;
            }

            Connect(connection, at);
            if (!_connections.GetValueOrDefault(connection.ConnectionId))
            {
                return;
            }

            Snapshot(at, connection.ConnectionId, "ConnectionSnapshot", batches, messages);
        }
    }

    /// <summary>The <c>summary</c> block of the manifest, with the figures as they stand.</summary>
    /// <param name="directives">The directives fired, as the manifest lists them.</param>
    /// <returns>The block.</returns>
    public JsonObject Summary(JsonArray directives)
    {
        lock (_sync)
        {
            var messages = new JsonObject();
            var offsets = new JsonObject();
            foreach (var channel in ChannelOrder)
            {
                if (!_channels.TryGetValue(channel, out var figures))
                {
                    continue;
                }

                var byMsgType = new JsonObject();
                foreach (var (msgType, count) in figures.ByMsgType)
                {
                    byMsgType[msgType.ToString(CultureInfo.InvariantCulture)] = count;
                }

                messages[channel] = new JsonObject { ["sent"] = figures.Sent, ["byMsgType"] = byMsgType };
                offsets[channel] = new JsonObject { ["first"] = figures.First, ["last"] = figures.Last, ["resent"] = figures.Resent };
            }

            return new JsonObject
            {
                ["messages"] = messages,
                ["offsets"] = offsets,
                ["matches"] = new JsonArray(_matches.Select(match => (JsonNode?)match.ToJson()).ToArray()),
                ["directives"] = directives,
                ["connections"] = _connections.Count,
                ["snapshots"] = new JsonObject
                {
                    ["connection"] = _snapshots.GetValueOrDefault("ConnectionSnapshot"),
                    ["recovery"] = _snapshots.GetValueOrDefault("RecoverySnapshot"),
                    ["booking"] = _snapshots.GetValueOrDefault("BookingSnapshot"),
                },
            };
        }
    }

    /// <summary>
    /// Opens a line file for reading, with the length of the lines written so far: a reader
    /// of a live run copies that many bytes and never half a line.
    /// </summary>
    /// <param name="file"><see cref="MessagesFile"/> or <see cref="EventsFile"/>.</param>
    /// <returns>The stream and the length to copy; null when the output holds no such file.</returns>
    public (Stream stream, long length)? OpenLines(string file)
    {
        lock (_sync)
        {
            if (_directory is null || _deleted)
            {
                return null;
            }

            var length = file == MessagesFile ? _messagesLength : _eventsLength;
            try
            {
                var stream = new FileStream(
                    Path.Combine(_directory, file),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return (stream, length);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Removes the run's directory with everything in it. Nothing is written or read after
    /// this, whatever it could remove.
    /// </summary>
    /// <returns>What the file system answered when part of the directory could not be removed; null when it is gone.</returns>
    public string? Delete()
    {
        lock (_sync)
        {
            _sealed = true;
            _deleted = true;
            Close();
            if (_directory is null)
            {
                return null;
            }

            string? left = null;
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    if (System.IO.Directory.Exists(_directory))
                    {
                        System.IO.Directory.Delete(_directory, recursive: true);
                    }

                    return null;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    left = exception.Message;
                    Thread.Sleep(20);
                }
            }

            return left;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _sealed = true;
            Close();
        }
    }

    private static FileStream Append(string path) =>
        new(path, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 1, FileOptions.None);

    private static string? SnapshotKind(int msgType) => msgType switch
    {
        2 => "ConnectionSnapshot",
        3 => "BookingSnapshot",
        5 => "RecoverySnapshot",
        _ => null,
    };

    private static void WriteChannels(Utf8JsonWriter writer, IReadOnlyList<string> channels)
    {
        writer.WriteStartArray("channels");
        foreach (var channel in channels)
        {
            writer.WriteStringValue(channel);
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// Moves the finished draft over the manifest. A reader that holds the manifest open on a
    /// file system that refuses the move then is waited for, briefly.
    /// </summary>
    /// <returns>False when the manifest was still held after the last attempt.</returns>
    private static bool Replace(string draft, string path, int attempts)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                File.Move(draft, path, overwrite: true);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10);
            }
        }

        return false;
    }

    /// <summary>Writes a sent message, the script entry of each item given by its position.</summary>
    private void WriteSent(DateTimeOffset at, IReadOnlyCollection<RunConnection> bound, Func<int, int?> scriptIndexOf, PlaybackMessage message)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(message);
        lock (_sync)
        {
            if (_sealed)
            {
                return;
            }

            foreach (var connection in bound)
            {
                Connect(connection, at);
            }

            // A connection the timeline has closed, or never took up, receives no line after that.
            var receivers = bound
                .Where(connection => connection.Channel == message.Channel && _connections.GetValueOrDefault(connection.ConnectionId))
                .Select(connection => connection.ConnectionId)
                .ToArray();
            if (receivers.Length == 0 || message.Method != HubMethods.OnUpdate || message.Payload is not IFeedMessage[] items || items.Length == 0)
            {
                return;
            }

            var payloads = items.Select(Payload).ToArray();
            foreach (var item in items)
            {
                Offset(message.Channel, item);
            }

            foreach (var receiver in receivers)
            {
                for (var index = 0; index < items.Length; index++)
                {
                    Line(at, receiver, message.Channel, scriptIndexOf(index), items[index], payloads[index]);
                }

                foreach (var kind in items.Select(item => SnapshotKind(item.MsgType)).OfType<string>().Distinct().ToArray())
                {
                    Snapshot(at, receiver, kind, 1, items.Count(item => SnapshotKind(item.MsgType) == kind));
                }
            }
        }
    }

    private byte[] Payload(IFeedMessage item) => JsonSerializer.SerializeToUtf8Bytes(item, item.GetType(), _payload);

    private MatchFigures MatchOf(string matchId)
    {
        if (!_matchesById.TryGetValue(matchId, out var match))
        {
            match = new MatchFigures(matchId);
            _matchesById.Add(matchId, match);
            _matches.Add(match);
        }

        return match;
    }

    private void Connect(RunConnection connection, DateTimeOffset at)
    {
        // A connection that closed before the run took it up is none of the run's: its close is already past.
        if (_sealed || connection.IsClosed || !_connections.TryAdd(connection.ConnectionId, true))
        {
            return;
        }

        Event(at, "connected", writer =>
        {
            writer.WriteString("connectionId", connection.ConnectionId);
            writer.WriteString("channel", connection.Channel);
            writer.WriteString("protocol", connection.Protocol);
            if (connection.SnapshotBatchSize is { } size)
            {
                writer.WriteNumber("snapshotBatchSize", size);
            }
            else
            {
                writer.WriteNull("snapshotBatchSize");
            }

            // The hubs take no offset from a connection.
            writer.WriteNull("offset");
        });
    }

    private void Snapshot(DateTimeOffset at, string connectionId, string kind, int batches, int messages)
    {
        _snapshots[kind] = _snapshots.GetValueOrDefault(kind) + 1;
        Event(at, "snapshotServed", writer =>
        {
            writer.WriteString("connectionId", connectionId);
            writer.WriteString("snapshot", kind);
            writer.WriteNumber("batches", batches);
            writer.WriteNumber("messages", messages);
        });
    }

    /// <summary>Takes the offset of one item sent once, to however many connections.</summary>
    private void Offset(string channel, IFeedMessage item)
    {
        var figures = ChannelOf(channel);
        if (!figures.Offsets.Add(item.Offset))
        {
            figures.Resent++;
        }

        figures.First = figures.First is { } first ? Math.Min(first, item.Offset) : item.Offset;
        figures.Last = figures.Last is { } last ? Math.Max(last, item.Offset) : item.Offset;
    }

    private ChannelFigures ChannelOf(string channel)
    {
        if (!_channels.TryGetValue(channel, out var figures))
        {
            figures = new ChannelFigures();
            _channels.Add(channel, figures);
        }

        return figures;
    }

    private void Line(DateTimeOffset at, string connectionId, string channel, int? scriptIndex, IFeedMessage item, byte[] payload)
    {
        var figures = ChannelOf(channel);
        figures.Sent++;
        figures.ByMsgType[item.MsgType] = figures.ByMsgType.GetValueOrDefault(item.MsgType) + 1;

        _buffer.ResetWrittenCount();
        using (var writer = new Utf8JsonWriter(_buffer, LineOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", ++_messageSeq);
            writer.WriteString("at", Timestamp(at));
            writer.WriteString("connectionId", connectionId);
            writer.WriteString("channel", channel);
            writer.WriteNumber("msgType", item.MsgType);
            writer.WriteNumber("offset", item.Offset);
            writer.WriteString("matchId", item.Id);
            if (scriptIndex is { } index)
            {
                writer.WriteNumber("scriptIndex", index);
            }
            else
            {
                writer.WriteNull("scriptIndex");
            }

            writer.WritePropertyName("payload");
            writer.WriteRawValue(payload, skipInputValidation: true);
            writer.WriteEndObject();
        }

        Write(ref _messages, ref _messagesLength);
    }

    /// <summary>Writes one line of the timeline; the caller holds the lock.</summary>
    private void Event(DateTimeOffset at, string kind, Action<Utf8JsonWriter>? fields)
    {
        if (_sealed)
        {
            return;
        }

        _buffer.ResetWrittenCount();
        using (var writer = new Utf8JsonWriter(_buffer, LineOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", ++_eventSeq);
            writer.WriteString("at", Timestamp(at));
            writer.WriteString("kind", kind);
            fields?.Invoke(writer);
            writer.WriteEndObject();
        }

        Write(ref _events, ref _eventsLength);
    }

    /// <summary>Appends the line in the buffer to a file, whole, and gives it to the file system.</summary>
    private void Write(ref FileStream? file, ref long length)
    {
        if (file is null)
        {
            return;
        }

        _buffer.GetSpan(1)[0] = LineEnd;
        _buffer.Advance(1);
        try
        {
            file.Write(_buffer.WrittenSpan);
            file.Flush();
            length += _buffer.WrittenCount;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Break(exception);
        }
    }

    private void Break(Exception exception)
    {
        _fault ??= exception.Message;
        Close();
    }

    private void Close()
    {
        _messages?.Dispose();
        _messages = null;
        _events?.Dispose();
        _events = null;
    }

    /// <summary>What one channel of the transcript holds.</summary>
    private sealed class ChannelFigures
    {
        public long Sent { get; set; }

        public SortedDictionary<int, long> ByMsgType { get; } = [];

        public HashSet<long> Offsets { get; } = [];

        public long? First { get; set; }

        public long? Last { get; set; }

        public long Resent { get; set; }
    }

    /// <summary>What the run played of one match.</summary>
    private sealed class MatchFigures
    {
        private readonly string _matchId;
        private readonly Dictionary<int, (string type, long offset)> _incidents = [];
        private int? _status;
        private long _statusOffset = long.MinValue;
        private Dictionary<string, int> _markets = Markets([]);
        private long _marketsOffset = long.MinValue;

        public MatchFigures(string matchId)
        {
            _matchId = matchId;
        }

        public void Take(IFeedMessage item)
        {
            switch (item)
            {
                case TimeTableItemModel timeTable when timeTable.Offset >= _statusOffset:
                    _status = timeTable.Status;
                    _statusOffset = timeTable.Offset;
                    break;
                case TradingInfoModel trading when trading.Offset >= _marketsOffset:
                    _markets = Markets(trading.Markets ?? []);
                    _marketsOffset = trading.Offset;
                    break;
                case IncidentModel incident when !_incidents.TryGetValue(incident.Index, out var kept) || incident.Offset >= kept.offset:
                    _incidents[incident.Index] = (incident.Type ?? "Undefined", incident.Offset);
                    break;
                default:
                    break;
            }
        }

        public JsonObject ToJson()
        {
            var markets = new JsonObject();
            foreach (var (status, count) in _markets)
            {
                markets[status] = count;
            }

            var incidents = new JsonObject();
            foreach (var type in _incidents.Values.GroupBy(incident => incident.type, StringComparer.Ordinal).OrderBy(type => type.Key, StringComparer.Ordinal))
            {
                incidents[type.Key] = type.Count();
            }

            return new JsonObject
            {
                ["matchId"] = _matchId,
                ["finalState"] = _status switch
                {
                    1 => "Not Started",
                    2 => "Started",
                    3 => "Finished",
                    4 => "Suspended",
                    5 => "Canceled",
                    null or 0 => "Undefined",
                    { } other => other.ToString(CultureInfo.InvariantCulture),
                },
                ["marketsByStatus"] = markets,
                ["incidentsByType"] = incidents,
            };
        }

        private static Dictionary<string, int> Markets(IEnumerable<MarketModel> markets)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["Opened"] = 0, ["Removed"] = 0, ["Resulted"] = 0 };
            foreach (var market in markets.Where(market => market is not null))
            {
                var status = StatusOf(market);
                counts[status] = counts.GetValueOrDefault(status) + 1;
            }

            return counts;
        }
    }
}
