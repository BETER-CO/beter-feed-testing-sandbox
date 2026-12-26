using System.Globalization;
using System.Net;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// A connection hold through the one container, with the sample consumer: the hold closes
/// its trading connection and refuses its retries, the run changes one match and unbooks
/// the other to no one, and the consumer that returns after the release is served that
/// state as its snapshot, then the message after the release.
/// </summary>
public partial class SandboxSmokeTests
{
    /// <summary>
    /// Two matches at the start. The hold lasts from 2 s to 4 s of the script: inside it the
    /// first match changes and the second is unbooked. One message follows the release. The
    /// <c>sportId</c> of an item is the script index of its entry, but for the second item
    /// of entry 0, which is 100.
    /// </summary>
    private const string HoldingCase = """
        {
          "version": "1.0.0",
          "description": "End-to-end test: a connectionHold on trading and its release, a changed match and an unbooked one inside the hold, and one message after the release.",
          "class": "transport-faults",
          "tags": ["transport-faults"],
          "terminal": "Finished",
          "maxAcceleration": 20,
          "script": [
            { "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "match-h", "sportId": 0, "markets": [], "timestamp": 1720799400000, "msgType": 1, "offset": 700 }, { "id": "match-u", "sportId": 100, "markets": [], "timestamp": 1720799400000, "msgType": 1, "offset": 701 } ] },
            { "at": 2000, "directive": "connectionHold", "channels": ["trading"] },
            { "at": 3000, "channel": "trading", "messageType": "trading", "value": [ { "id": "match-h", "sportId": 2, "markets": [], "timestamp": 1720799403000, "msgType": 1, "offset": 702 } ] },
            { "at": 3200, "channel": "trading", "messageType": "subscriptions_removed", "value": { "ids": ["match-u"] } },
            { "at": 4000, "directive": "connectionRelease", "channels": ["trading"] },
            { "at": 5000, "channel": "trading", "messageType": "trading", "value": [ { "id": "match-h", "sportId": 5, "markets": [], "timestamp": 1720799405000, "msgType": 1, "offset": 703 } ] }
          ]
        }
        """;

    /// <summary>The lowest acceleration a run accepts, and the <c>maxAcceleration</c> of the case.</summary>
    /// <param name="acceleration">The acceleration of the run.</param>
    [Theory]
    [InlineData(0.25)]
    [InlineData(20)]
    public async Task SampleConsumer_HeldAwayFromTrading_ReturnsAfterTheRelease_ToTheStateOfTheHold_ThenTheNextMessage(double acceleration)
    {
        var apiKey = Guid.NewGuid();
        var sink = new RecordingSink();
        await using var services = ConsumerServices(sink, apiKey);
        var clients = ClientsOf(services);
        using var timeout = new CancellationTokenSource(Patience);
        string? runId = null;

        try
        {
            // Connected before the run, the consumer ends an empty snapshot on every hub.
            await Task.WhenAll(clients.Select(client => client.ConnectAsync(timeout.Token)));
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 1, Patience);
            }

            runId = await StartHoldingCaseAsync(apiKey, acceleration);
            await WaitForCompletedAsync(runId, RunPatience);
            await WaitUntilAsync(() => sink.TradingUpdates.Count >= 3, Patience);

            // Entry 0; nothing of the hold; the snapshot of the return, without the unbooked
            // match and with the changed one; then the entry after the release. The same at
            // every acceleration: the clock stands still from the release to the return.
            var updates = sink.TradingUpdates;
            Assert.Equal(3, updates.Count);
            Assert.Equal(new (int?, int)[] { (0, 1), (100, 1) }, updates[0]);
            Assert.Equal(new (int?, int)[] { (2, ConnectionSnapshot) }, updates[1]);
            Assert.Equal(new (int?, int)[] { (5, 1) }, updates[2]);
            Assert.Equal(2, sink.EndedSnapshots(ChannelNames.Trading));

            // The hubs the hold does not name keep their connections: the one snapshot of the connect.
            foreach (var channel in Channels.Where(channel => channel != ChannelNames.Trading))
            {
                Assert.Equal(1, sink.EndedSnapshots(channel));
            }

            using var run = await GetJson($"/api/runs/{runId}");
            var summary = run.RootElement.GetProperty("summary");
            Assert.Equal(
                new[] { "connectionHold", "connectionRelease" },
                summary.GetProperty("directives").EnumerateArray().Select(fired => fired.GetProperty("directive").GetString()));
            var hold = Assert.Single(summary.GetProperty("connectionHolds").EnumerateArray());
            Assert.Equal(1, hold.GetProperty("scriptIndex").GetInt32());
            Assert.Equal(ChannelNames.Trading, Assert.Single(hold.GetProperty("channels").EnumerateArray()).GetString());
            var (heldAt, releasedAt, returnedAt) = (Instant(hold, "heldAt"), Instant(hold, "releasedAt"), Instant(hold, "returnedAt"));
            Assert.True(heldAt < releasedAt && releasedAt <= returnedAt, $"held {heldAt:O}, released {releasedAt:O}, returned {returnedAt:O}");

            // The timeline: both lines, and no connect of the key served between them.
            var kinds = await TimelineKindsAsync(runId);
            var held = Array.IndexOf(kinds, "connectionHeld");
            var released = Array.IndexOf(kinds, "connectionReleased");
            Assert.True(held >= 0 && released > held, string.Join(", ", kinds));
            Assert.DoesNotContain("connected", kinds[held..released]);
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    [Fact]
    public async Task ConnectOfTheHeldKey_GetsNoHttpAnswer_FromTheHoldToTheRelease_WhileAnotherKeyAndAnotherHubAreServed()
    {
        var (apiKey, other) = (Guid.NewGuid(), Guid.NewGuid());
        var sink = new RecordingSink();
        await using var services = ConsumerServices(sink, apiKey);
        var clients = ClientsOf(services);
        using var timeout = new CancellationTokenSource(Patience);
        string? runId = null;

        try
        {
            await Task.WhenAll(clients.Select(client => client.ConnectAsync(timeout.Token)));
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 1, Patience);
            }

            // At the lowest acceleration the hold lasts 8 s: the connects below fall inside it.
            runId = await StartHoldingCaseAsync(apiKey, 0.25);
            await HoldAsync(runId, hold => hold.GetProperty("releasedAt").ValueKind == JsonValueKind.Null, RunPatience);

            // No HTTP answer for the key on the held hub, by query and by header.
            await Assert.ThrowsAsync<HttpRequestException>(() => NegotiateAsync(ChannelNames.Trading, query: apiKey));
            await Assert.ThrowsAsync<HttpRequestException>(() => NegotiateAsync(ChannelNames.Trading, header: apiKey));

            // Another key on the held hub, and the key on a hub the hold does not name, are served.
            Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(ChannelNames.Trading, query: other));
            Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(ChannelNames.Scoreboard, query: apiKey));

            // The hold still lasts, so every connect above fell inside it, and the consumer holds entry 0 alone.
            using (var run = await GetJson($"/api/runs/{runId}"))
            {
                var hold = Assert.Single(run.RootElement.GetProperty("summary").GetProperty("connectionHolds").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, hold.GetProperty("releasedAt").ValueKind);
                Assert.Equal(JsonValueKind.Null, hold.GetProperty("returnedAt").ValueKind);
                Assert.Single(sink.TradingUpdates);
            }

            // After the release the consumer returns, and a connect of the key is answered again.
            await HoldAsync(runId, hold => hold.GetProperty("returnedAt").ValueKind == JsonValueKind.String, RunPatience);
            Assert.Equal(HttpStatusCode.OK, await NegotiateAsync(ChannelNames.Trading, query: apiKey));
            await WaitForCompletedAsync(runId, RunPatience);
            Assert.DoesNotContain("connected", (await TimelineKindsAsync(runId)).SkipWhile(kind => kind != "connectionHeld").TakeWhile(kind => kind != "connectionReleased"));
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    private static DateTimeOffset Instant(JsonElement hold, string key) =>
        DateTimeOffset.Parse(hold.GetProperty(key).GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private async Task<string> StartHoldingCaseAsync(Guid apiKey, double acceleration)
    {
        using var loaded = await PostJson("/api/cases", HoldingCase);
        var caseId = loaded.RootElement.GetProperty("caseId").GetInt32();
        using var created = await PostJson(
            "/api/runs",
            $$"""{"caseId":{{caseId}},"apiKey":"{{apiKey}}","acceleration":{{acceleration.ToString(CultureInfo.InvariantCulture)}}}""");
        return created.RootElement.GetProperty("runId").GetString()!;
    }

    /// <summary>Waits until the first hold in the summary of a run meets a condition.</summary>
    private async Task HoldAsync(string runId, Func<JsonElement, bool> met, TimeSpan patience)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            using var run = await GetJson($"/api/runs/{runId}");
            if (run.RootElement.GetProperty("summary").TryGetProperty("connectionHolds", out var holds)
                && holds.GetArrayLength() > 0
                && met(holds[0]))
            {
                return;
            }

            Assert.True(watch.Elapsed < patience, $"The hold of run {runId} did not reach the awaited state within {patience}: {run.RootElement}");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>The <c>kind</c> of every line of the timeline of a run, in order.</summary>
    private async Task<string[]> TimelineKindsAsync(string runId)
    {
        var text = await _sandbox.Client.GetStringAsync(new Uri($"/api/runs/{runId}/events", UriKind.Relative));
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line =>
            {
                using var parsed = JsonDocument.Parse(line);
                return parsed.RootElement.GetProperty("kind").GetString()!;
            })
            .ToArray();
    }

    /// <summary>Sends the negotiate request of a hub connection with a key, in the query or in the header.</summary>
    private async Task<HttpStatusCode> NegotiateAsync(string channel, Guid? query = null, Guid? header = null)
    {
        var path = $"/{channel}/negotiate?negotiateVersion=1" + (query is { } inQuery ? $"&ApiKey={inQuery}" : string.Empty);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative));
        if (header is { } inHeader)
        {
            request.Headers.Add("ApiKey", inHeader.ToString());
        }

        using var response = await _sandbox.Client.SendAsync(request);
        return response.StatusCode;
    }
}
