using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Description;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.UnitTests.Api;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using LateApexEarlySpeed.Json.Schema;
using Microsoft.AspNetCore.SignalR.Client;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// The output of a run on a test host: the three files under the output directory, the same
/// bytes over the run operations, while the run plays and after it ended. The cases are those
/// of <c>Fixtures/runs</c>.
/// </summary>
[Collection(SmallHosts.Name)]
public class RunOutputFilesTests : IClassFixture<SandboxHost>
{
    private static readonly IReadOnlyDictionary<string, JsonObject> Schemas = ContractResources.LoadSchemas();
    private static readonly JsonValidator RunManifest = new(Schemas["../schemas/run-output/v1/run.schema.json"].ToJsonString());
    private static readonly JsonValidator MessageLine = new(Schemas["../schemas/run-output/v1/message.schema.json"].ToJsonString());
    private static readonly JsonValidator EventLine = new(Schemas["../schemas/run-output/v1/event.schema.json"].ToJsonString());

    /// <summary>What a line of the timeline may carry: nothing of it names the client.</summary>
    private static readonly Dictionary<string, string[]> EventFields = new(StringComparer.Ordinal)
    {
        ["runStarted"] = ["seq", "at", "kind"],
        ["runCompleted"] = ["seq", "at", "kind"],
        ["runStopped"] = ["seq", "at", "kind"],
        ["runFailed"] = ["seq", "at", "kind"],
        ["connected"] = ["seq", "at", "kind", "connectionId", "channel", "protocol", "snapshotBatchSize", "offset"],
        ["disconnected"] = ["seq", "at", "kind", "connectionId", "by"],
        ["snapshotServed"] = ["seq", "at", "kind", "connectionId", "snapshot", "batches", "messages"],
        ["heartbeatStopped"] = ["seq", "at", "kind", "channels", "scriptIndex"],
        ["heartbeatResumed"] = ["seq", "at", "kind", "channels", "scriptIndex"],
        ["directiveFired"] = ["seq", "at", "kind", "directive", "scriptIndex", "channels"],
    };

    private readonly SandboxHost _host;

    public RunOutputFilesTests(SandboxHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task CompletedRun_LeavesItsThreeFiles_ThatValidate_AndTheOperationsReturnTheirBytes()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "four-channels");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);

        var manifestBytes = await File.ReadAllBytesAsync(FileOf(runId, RunOutput.ManifestFile));
        var messageBytes = await File.ReadAllBytesAsync(FileOf(runId, RunOutput.MessagesFile));
        var eventBytes = await File.ReadAllBytesAsync(FileOf(runId, RunOutput.EventsFile));
        Assert.Equal(manifestBytes, await BytesAsync($"/api/runs/{runId}"));
        Assert.Equal(messageBytes, await BytesAsync($"/api/runs/{runId}/messages", "application/x-ndjson"));
        Assert.Equal(eventBytes, await BytesAsync($"/api/runs/{runId}/events", "application/x-ndjson"));
        Assert.Equal(
            new[] { RunOutput.EventsFile, RunOutput.MessagesFile, RunOutput.ManifestFile },
            Directory.GetFiles(Path.GetDirectoryName(FileOf(runId, RunOutput.ManifestFile))!).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        using var manifest = JsonDocument.Parse(manifestBytes);
        var messages = Lines(messageBytes);
        var events = Lines(eventBytes);
        Assert.Null(RunManifest.Failure(manifest.RootElement));
        Assert.All(messages, line => Assert.Null(MessageLine.Failure(line)));
        Assert.All(events, line => Assert.Null(EventLine.Failure(line)));
        Assert.Equal("completed", manifest.RootElement.GetProperty("status").GetString());
        var summary = manifest.RootElement.GetProperty("summary");

        // The run plays its one match under an identifier of its own, the same in the transcript and the summary.
        var match = Assert.Single(summary.GetProperty("matches").EnumerateArray());
        var matchId = match.GetProperty("matchId").GetString();
        Assert.NotEqual("match-a", matchId);

        // The transcript: gapless, and per connection the items that connection received, in the order and the form it received them.
        Assert.Equal(Enumerable.Range(1, messages.Length).Select(seq => (long)seq), messages.Select(line => line.GetProperty("seq").GetInt64()));
        Assert.All(FeedConsumer.Channels, channel =>
        {
            var received = consumer.AllUpdates(channel).SelectMany(items => items.EnumerateArray()).ToArray();
            var written = messages.Where(line => line.GetProperty("connectionId").GetString() == consumer.ConnectionId(channel)).ToArray();
            Assert.NotEmpty(received);
            Assert.Equal(received.Length, written.Length);
            Assert.All(received.Zip(written), pair =>
            {
                Assert.True(JsonElement.DeepEquals(pair.First, pair.Second.GetProperty("payload")), $"{channel}: {pair.First} was received, {pair.Second} was written.");
                Assert.Equal(channel, pair.Second.GetProperty("channel").GetString());
                Assert.Equal(pair.First.GetProperty("msgType").GetInt32(), pair.Second.GetProperty("msgType").GetInt32());
                Assert.Equal(pair.First.GetProperty("offset").GetInt64(), pair.Second.GetProperty("offset").GetInt64());
                Assert.Equal(matchId, pair.Second.GetProperty("matchId").GetString());
                Assert.Equal(matchId, pair.First.GetProperty("id").GetString());
            });
        });
        Assert.Equal(messages.Length, FeedConsumer.Channels.Sum(channel => consumer.AllUpdates(channel).Sum(items => items.GetArrayLength())));

        // The entry of two items is two lines of one script entry, the system event is none.
        Assert.Equal(2, messages.Count(line => line.GetProperty("scriptIndex").ValueKind == JsonValueKind.Number && line.GetProperty("scriptIndex").GetInt32() == 6));
        Assert.DoesNotContain(messages, line => line.GetProperty("scriptIndex").ValueKind == JsonValueKind.Number && line.GetProperty("scriptIndex").GetInt32() == 5);

        // The timeline: the run, its four connections and their snapshots, the directive and the silence it began.
        Assert.Equal(Enumerable.Range(1, events.Length).Select(seq => (long)seq), events.Select(line => line.GetProperty("seq").GetInt64()));
        Assert.Equal("runStarted", Kind(events[0]));
        Assert.Equal("runCompleted", Kind(events[^1]));
        Assert.All(events, line => Assert.Equal(EventFields[Kind(line)].Order(), line.EnumerateObject().Select(field => field.Name).Order()));
        var connected = events.Where(line => Kind(line) == "connected").ToArray();
        Assert.Equal(
            FeedConsumer.Channels.Select(channel => $"{consumer.ConnectionId(channel)} {channel} json").Order(),
            connected.Select(line => $"{line.GetProperty("connectionId").GetString()} {line.GetProperty("channel").GetString()} {line.GetProperty("protocol").GetString()}").Order());
        Assert.All(connected, line => Assert.Equal(JsonValueKind.Null, line.GetProperty("snapshotBatchSize").ValueKind));
        Assert.Equal(4, events.Count(line => Kind(line) == "snapshotServed" && line.GetProperty("snapshot").GetString() == "ConnectionSnapshot"));
        var fired = Assert.Single(events, line => Kind(line) == "directiveFired");
        var stopped = Assert.Single(events, line => Kind(line) == "heartbeatStopped");
        Assert.Equal(3, stopped.GetProperty("scriptIndex").GetInt32());
        Assert.Equal(new[] { "trading" }, stopped.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
        Assert.Equal(fired.GetProperty("seq").GetInt64() + 1, stopped.GetProperty("seq").GetInt64());
        Assert.DoesNotContain(events, line => Kind(line) is "heartbeatResumed" or "disconnected" or "rateLimited");

        // The summary agrees with the two files.
        Assert.Equal(4, summary.GetProperty("connections").GetInt32());
        var directive = Assert.Single(summary.GetProperty("directives").EnumerateArray());
        Assert.Equal(fired.GetProperty("at").GetString(), directive.GetProperty("at").GetString());
        Assert.Equal(fired.GetProperty("scriptIndex").GetInt32(), directive.GetProperty("scriptIndex").GetInt32());
        Assert.Equal(fired.GetProperty("directive").GetString(), directive.GetProperty("directive").GetString());
        Assert.Equal(new[] { "trading" }, directive.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
        Assert.All(FeedConsumer.Channels, channel =>
        {
            var written = messages.Where(line => line.GetProperty("channel").GetString() == channel).ToArray();
            var figures = summary.GetProperty("messages").GetProperty(channel);
            Assert.Equal(written.Length, figures.GetProperty("sent").GetInt32());
            Assert.Equal(
                written.GroupBy(line => line.GetProperty("msgType").GetInt32()).ToDictionary(group => group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), group => group.Count()),
                figures.GetProperty("byMsgType").EnumerateObject().ToDictionary(field => field.Name, field => field.Value.GetInt32()));
            var offsets = summary.GetProperty("offsets").GetProperty(channel);
            Assert.Equal(written.Min(line => line.GetProperty("offset").GetInt64()), offsets.GetProperty("first").GetInt64());
            Assert.Equal(written.Max(line => line.GetProperty("offset").GetInt64()), offsets.GetProperty("last").GetInt64());
        });
        foreach (var (kind, key) in new[] { ("ConnectionSnapshot", "connection"), ("RecoverySnapshot", "recovery"), ("BookingSnapshot", "booking") })
        {
            Assert.Equal(
                events.Count(line => Kind(line) == "snapshotServed" && line.GetProperty("snapshot").GetString() == kind),
                summary.GetProperty("snapshots").GetProperty(key).GetInt32());
        }

        Assert.Equal("Started", match.GetProperty("finalState").GetString());
        Assert.Equal("""{"Opened":0,"Removed":0,"Resulted":0}""", match.GetProperty("marketsByStatus").GetRawText());
        Assert.Equal("""{"1029":1}""", match.GetProperty("incidentsByType").GetRawText());
    }

    [Fact]
    public async Task PlayingRun_IsReadWhileItPlays_AndItsManifestFileFollowsEveryStatus()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "drop-at-offset");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();
        var waiting = await File.ReadAllBytesAsync(FileOf(runId, RunOutput.ManifestFile));
        var nothingYet = await BytesAsync($"/api/runs/{runId}/events", "application/x-ndjson");

        string[] dropped;
        string[] kept;
        byte[] playing;
        JsonElement[] live;
        await using (var consumer = await FeedConsumer.ConnectAsync(_host, apiKey))
        {
            dropped = [consumer.ConnectionId(ChannelNames.Trading), consumer.ConnectionId(ChannelNames.Scoreboard)];
            kept = [consumer.ConnectionId(ChannelNames.Timetable), consumer.ConnectionId(ChannelNames.Incident)];
            playing = await File.ReadAllBytesAsync(FileOf(runId, RunOutput.ManifestFile));
            await consumer.WaitForStateAsync(ChannelNames.Trading, HubConnectionState.Disconnected, RunsClient.Patience);
            await consumer.WaitForStateAsync(ChannelNames.Scoreboard, HubConnectionState.Disconnected, RunsClient.Patience);
            live = await WaitForEventsAsync(runId, events => events.Count(line => Kind(line) == "disconnected") == 2);
            Assert.Equal("playing", (await RunsClient.GetAsync(_host, runId)).GetProperty("status").GetString());
        }

        var closed = await WaitForEventsAsync(runId, events => events.Count(line => Kind(line) == "disconnected") == 4);
        await RunsClient.StopAsync(_host, runId);
        var stopped = await File.ReadAllBytesAsync(FileOf(runId, RunOutput.ManifestFile));
        var events = Lines(await File.ReadAllBytesAsync(FileOf(runId, RunOutput.EventsFile)));

        Assert.Equal("waiting", Status(waiting));
        Assert.Empty(nothingYet);
        Assert.Equal("playing", Status(playing));
        Assert.Equal("stopped", Status(stopped));
        Assert.Equal(stopped, await BytesAsync($"/api/runs/{runId}"));
        Assert.All(new[] { waiting, playing, stopped }, bytes =>
        {
            using var manifest = JsonDocument.Parse(bytes);
            Assert.Null(RunManifest.Failure(manifest.RootElement));
        });

        // The live read held whole lines only, and the lines of the file begin with them.
        Assert.All(events, line => Assert.Null(EventLine.Failure(line)));
        Assert.Equal(live.Select(line => line.GetRawText()), events.Take(live.Length).Select(line => line.GetRawText()));
        Assert.Equal(closed.Select(line => line.GetRawText()), events.Take(closed.Length).Select(line => line.GetRawText()));
        Assert.Equal("runStarted", Kind(events[0]));
        Assert.Equal("runStopped", Kind(events[^1]));
        Assert.Equal(
            dropped.Order(),
            events.Where(line => Kind(line) == "disconnected" && line.GetProperty("by").GetString() == "server").Select(line => line.GetProperty("connectionId").GetString()).Order());
        Assert.Equal(
            kept.Order(),
            events.Where(line => Kind(line) == "disconnected" && line.GetProperty("by").GetString() == "client").Select(line => line.GetProperty("connectionId").GetString()).Order());
        var fired = Assert.Single(events, line => Kind(line) == "directiveFired");
        Assert.All(
            events.Where(line => Kind(line) == "disconnected" && line.GetProperty("by").GetString() == "server"),
            line => Assert.True(line.GetProperty("seq").GetInt64() > fired.GetProperty("seq").GetInt64()));
        using var last = JsonDocument.Parse(stopped);
        Assert.Equal(4, last.RootElement.GetProperty("summary").GetProperty("connections").GetInt32());
    }

    [Fact]
    public async Task SnapshotCutByADrop_IsNoSnapshotServed_AndTheReconnectIsAConnectionOfItsOwn()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "drop-mid-snapshot");
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        var runId = run.GetProperty("runId").GetString();

        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey, snapshotBatchSize: 1, reconnects: true);
        await consumer.WaitForReconnectsAsync(ChannelNames.Trading, 1, RunsClient.Patience);
        var reconnected = consumer.ConnectionId(ChannelNames.Trading);
        var events = await WaitForEventsAsync(runId, lines => Array.Exists(lines, line =>
            Kind(line) == "snapshotServed" && line.GetProperty("connectionId").GetString() == reconnected));
        var messages = Lines(await BytesAsync($"/api/runs/{runId}/messages", "application/x-ndjson"));
        var manifest = await RunsClient.GetAsync(_host, runId);
        await RunsClient.StopAsync(_host, runId);

        var trading = events.Where(line => Kind(line) == "connected" && line.GetProperty("channel").GetString() == ChannelNames.Trading).ToArray();
        Assert.Equal(2, trading.Length);
        Assert.All(trading, line => Assert.Equal(1, line.GetProperty("snapshotBatchSize").GetInt32()));
        var first = trading.Select(line => line.GetProperty("connectionId").GetString()).Single(id => id != reconnected);
        var cut = Assert.Single(events, line => Kind(line) == "disconnected");
        Assert.Equal(first, cut.GetProperty("connectionId").GetString());
        Assert.Equal("server", cut.GetProperty("by").GetString());
        Assert.DoesNotContain(events, line => Kind(line) == "snapshotServed" && line.GetProperty("connectionId").GetString() == first);
        var served = Assert.Single(events, line => Kind(line) == "snapshotServed" && line.GetProperty("connectionId").GetString() == reconnected);
        Assert.Equal("ConnectionSnapshot", served.GetProperty("snapshot").GetString());
        Assert.Equal(3, served.GetProperty("batches").GetInt32());
        Assert.Equal(3, served.GetProperty("messages").GetInt32());

        // Two batches reached the first connection before the drop, three the second.
        Assert.Equal(2, messages.Count(line => line.GetProperty("connectionId").GetString() == first));
        Assert.Equal(3, messages.Count(line => line.GetProperty("connectionId").GetString() == reconnected));
        Assert.All(messages, line => Assert.Null(MessageLine.Failure(line)));
        Assert.All(messages, line => Assert.Equal(2, line.GetProperty("msgType").GetInt32()));
        Assert.Equal(5, manifest.GetProperty("summary").GetProperty("connections").GetInt32());
        Assert.Equal(2, manifest.GetProperty("summary").GetProperty("offsets").GetProperty(ChannelNames.Trading).GetProperty("resent").GetInt32());
    }

    [Fact]
    public async Task RunStartedNow_ThatNoConnectionTakes_CompletesWithNoConnection_AndAnEmptyTranscript()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "four-channels");
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = Guid.NewGuid().ToString(), start = "now" });
        var runId = run.GetProperty("runId").GetString();

        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        var events = Lines(await BytesAsync($"/api/runs/{runId}/events", "application/x-ndjson"));

        Assert.Empty(await BytesAsync($"/api/runs/{runId}/messages", "application/x-ndjson"));
        Assert.Empty(await File.ReadAllBytesAsync(FileOf(runId, RunOutput.MessagesFile)));
        Assert.Equal(new[] { "runStarted", "directiveFired", "heartbeatStopped", "runCompleted" }, events.Select(Kind));
        var summary = manifest.GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("connections").GetInt32());
        Assert.Equal("{}", summary.GetProperty("messages").GetRawText());
        Assert.Equal("{}", summary.GetProperty("offsets").GetRawText());
        Assert.Equal("""{"connection":0,"recovery":0,"booking":0}""", summary.GetProperty("snapshots").GetRawText());
        Assert.Equal("Started", Assert.Single(summary.GetProperty("matches").EnumerateArray()).GetProperty("finalState").GetString());
        Assert.Null(RunManifest.Failure(manifest));
    }

    [Fact]
    public async Task DeleteRun_RemovesItsDirectory_AndItsOutputIsNotFound()
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, "forty-seconds");
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = Guid.NewGuid().ToString(), start = "now" });
        var runId = run.GetProperty("runId").GetString();
        var directory = Path.GetDirectoryName(FileOf(runId, RunOutput.ManifestFile))!;
        var (whilePlaying, _) = await RunsClient.SendAsync(_host, HttpMethod.Delete, $"/api/runs/{runId}", null);
        var kept = Directory.Exists(directory);
        await RunsClient.StopAsync(_host, runId);

        var (deleted, _) = await RunsClient.SendAsync(_host, HttpMethod.Delete, $"/api/runs/{runId}", null);

        Assert.Equal(HttpStatusCode.Conflict, whilePlaying);
        Assert.True(kept);
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        Assert.False(Directory.Exists(directory));
        foreach (var path in new[] { $"/api/runs/{runId}", $"/api/runs/{runId}/messages", $"/api/runs/{runId}/events" })
        {
            var (status, body) = await RunsClient.SendAsync(_host, HttpMethod.Get, path, null);
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("not_found", body.GetProperty("error").GetString());
        }
    }

    [Theory]
    [InlineData("messages")]
    [InlineData("events")]
    public async Task OutputOfAnUnknownRun_IsNotFound(string stream)
    {
        var (status, body) = await RunsClient.SendAsync(_host, HttpMethod.Get, $"/api/runs/r-20260101-0000-0000/{stream}", null);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("not_found", body.GetProperty("error").GetString());
    }

    private static string Kind(JsonElement line) => line.GetProperty("kind").GetString();

    private static string Status(byte[] manifest)
    {
        using var document = JsonDocument.Parse(manifest);
        return document.RootElement.GetProperty("status").GetString();
    }

    private static JsonElement[] Lines(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        Assert.True(text.Length == 0 || text.EndsWith('\n'), "The stream ends inside a line.");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }

    private string FileOf(string runId, string file) =>
        Path.Combine(_host.OutputDirectory, RunOutputOptions.RunsFolder, runId, file);

    private async Task<byte[]> BytesAsync(string path, string mediaType = "application/json")
    {
        using var response = await _host.Client.GetAsync(new Uri(path, UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsByteArrayAsync();
    }

    /// <summary>Reads the timeline of a live run over the operation until it holds what the test waits for.</summary>
    private async Task<JsonElement[]> WaitForEventsAsync(string runId, Func<JsonElement[], bool> reached)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var events = Lines(await BytesAsync($"/api/runs/{runId}/events", "application/x-ndjson"));
            if (reached(events))
            {
                return events;
            }

            Assert.True(watch.Elapsed < RunsClient.Patience, $"The timeline of {runId} holds {string.Join(", ", events.Select(Kind))} after {RunsClient.Patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
    }
}
