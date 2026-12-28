using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Description;
using Beter.Feed.TestingSandbox.Server.UnitTests.Api;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using LateApexEarlySpeed.Json.Schema;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// <c>POST /feed/Recovery/v1/recovery-request</c> on a host: its refusals, and what a served
/// request delivers, before and after a <c>retentionEnd</c>, while the run stands in a
/// <c>recoveryWait</c>, the last entry of its script included. The case is <c>recovery</c> of
/// <c>Fixtures/runs</c>.
/// </summary>
public class RecoveryRequestTests : IClassFixture<SandboxHost>
{
    private const string UnknownMatch = "0b9c5a52-6c55-4a4c-8f0d-6f8f0f0a7b11";

    private static readonly JsonValidator RunManifest =
        new(ContractResources.LoadSchemas()["../schemas/run-output/v1/run.schema.json"].ToJsonString());

    private static readonly JsonValidator TimelineLine =
        new(ContractResources.LoadSchemas()["../schemas/run-output/v1/event.schema.json"].ToJsonString());

    private static readonly JsonValidator Error = ContractComponent.Validator("RecoveryError");

    private readonly SandboxHost _host;

    public RecoveryRequestTests(SandboxHost host)
    {
        _host = host;
    }

    public static TheoryData<string, string, string> RefusedBodies => new()
    {
        { "no body", string.Empty, "MISSING_MATCH_ID" },
        { "malformed JSON", "{\"matchId\":", "MISSING_MATCH_ID" },
        { "not an object", "[]", "MISSING_MATCH_ID" },
        { "no matchId", "{}", "MISSING_MATCH_ID" },
        { "matchId empty", """{"matchId":""}""", "EMPTY_MATCH_ID" },
        { "matchId no UUID", """{"matchId":"match-a"}""", "INVALID_UUID" },
        { "matchId a number", """{"matchId":5}""", "INVALID_UUID" },
        { "matchId null", """{"matchId":null}""", "INVALID_UUID" },
        { "matchId of a lone surrogate", """{"matchId":"\ud800"}""", "INVALID_UUID" },
        { "a name of a lone surrogate", """{"\ud800":"0b9c5a52-6c55-4a4c-8f0d-6f8f0f0a7b11"}""", "MISSING_MATCH_ID" },
        { "a name that starts as matchId, with a lone surrogate", """{"matc\ud800":"0b9c5a52-6c55-4a4c-8f0d-6f8f0f0a7b11"}""", "MISSING_MATCH_ID" },
        { "matchId of no run", $$"""{"matchId":"{{UnknownMatch}}"}""", "UNAVAILABLE_MATCH_ID" },
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    public async Task Request_WithABadBody_IsRefused_With400AndTheCodeOfTheFeed(string cause, string body, string code)
    {
        var (status, answer) = await RequestAsync(Guid.NewGuid().ToString(), body);

        Assert.True(status == HttpStatusCode.BadRequest, $"{cause}: {(int)status} {answer}");
        AssertError(answer, code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Request_WithoutAGuidAsApiKey_IsRefused_With401_WhateverItsBody(string apiKey)
    {
        var (status, answer) = await RequestAsync(apiKey, "{}");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        AssertError(answer, "AUTH_INVALID_TOKEN");
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("text/plain; charset=utf-8")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("no-media-type")]
    public async Task Request_OfAnotherContentTypeThanJson_IsRefused_AsABodyWithoutAMatchId_AfterItsKey(string contentType)
    {
        const string body = $$"""{"matchId":"{{UnknownMatch}}"}""";

        var (status, answer) = await RequestAsync(Guid.NewGuid().ToString(), body, contentType);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertError(answer, "MISSING_MATCH_ID");
        (status, answer) = await RequestAsync("not-a-guid", body, contentType);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        AssertError(answer, "AUTH_INVALID_TOKEN");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application/json; charset=utf-8")]
    public async Task Request_OfJson_OrWithoutAContentType_HasItsBodyRead(string contentType)
    {
        var (status, answer) = await RequestAsync(Guid.NewGuid().ToString(), $$"""{"matchId":"{{UnknownMatch}}"}""", contentType);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertError(answer, "UNAVAILABLE_MATCH_ID");
    }

    [Fact]
    public async Task Request_OfARunThatWaitsForAConnection_IsUnavailable_AndTheRunWaitsOn()
    {
        var apiKey = Guid.NewGuid();
        var caseId = await RunsClient.LoadCaseAsync(_host, "recovery");
        var runId = (await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() })).GetProperty("runId").GetString();

        var (status, answer) = await RequestAsync(apiKey.ToString(), $$"""{"matchId":"{{UnknownMatch}}"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertError(answer, "UNAVAILABLE_MATCH_ID");
        Assert.Equal("waiting", (await RunsClient.GetAsync(_host, runId)).GetProperty("status").GetString());
        Assert.Empty(await LinesAsync(runId, "events"));
        await RunsClient.StopAsync(_host, runId);
    }

    [Fact]
    public async Task Request_InARecoveryWait_DeliversTheKeptStateOfAMatchUnderRetentionEnd_AsMsgType5_AndTheRunGoesOn_ToCompletedAfterAWaitAsItsLastEntry()
    {
        var apiKey = Guid.NewGuid();
        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        var caseId = await RunsClient.LoadCaseAsync(_host, "recovery");
        var runId = (await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() })).GetProperty("runId").GetString();
        var wait = await WaitForRecoveryWaitAsync(runId);
        Assert.Equal(8, wait.GetProperty("scriptIndex").GetInt32());
        Assert.Equal(JsonValueKind.Null, wait.GetProperty("requestedAt").ValueKind);
        await consumer.WaitForUpdatesAsync(ChannelNames.Timetable, 2, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 2, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Scoreboard, 1, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Incident, 2, RunsClient.Patience);
        var sent = Items(consumer);
        var matches = wait.GetProperty("matchIds").EnumerateArray().Select(id => id.GetString()).ToArray();
        Assert.Equal(consumer.Updates(ChannelNames.Timetable).Select(items => items[0].GetProperty("id").GetString()), matches);

        // A connect after the retentionEnd: the first match on time_table alone, the second everywhere.
        await using (var returned = await FeedConsumer.ConnectAsync(_host, apiKey))
        {
            AssertCutSnapshot(returned, 7);
        }

        await WaitForDisconnectedAsync(runId, 4);

        var (status, answer) = await RequestAsync(apiKey.ToString().ToUpperInvariant(), $$"""{"matchId":"{{matches[0]}}"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""{"code":"SUCCESS"}""", answer.GetRawText());
        await consumer.WaitForUpdatesAsync(ChannelNames.Timetable, 3, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 3, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Scoreboard, 2, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Incident, 3, RunsClient.Patience);
        AssertRecovered(consumer.Updates(ChannelNames.Timetable)[2], sent, 0);
        AssertRecovered(consumer.Updates(ChannelNames.Trading)[2], sent, 1);
        AssertRecovered(consumer.Updates(ChannelNames.Scoreboard)[1], sent, 2);
        AssertRecovered(consumer.Updates(ChannelNames.Incident)[2], sent, 3, 4);

        // The run goes on to its second wait. The state is as it was: the match stays out of a later connect snapshot.
        await WaitForRecoveryWaitAsync(runId, 2);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 4, RunsClient.Patience);
        var update = consumer.Updates(ChannelNames.Trading)[3][0];
        sent.Add(update.GetProperty("sportId").GetInt32(), update);
        await using (var later = await FeedConsumer.ConnectAsync(_host, apiKey))
        {
            AssertCutSnapshot(later, 9);
        }

        await WaitForDisconnectedAsync(runId, 8);

        // An ordinary match, in the wait that ends the script: the channels that hold nothing of it receive nothing.
        (status, _) = await RequestAsync(apiKey.ToString(), $$"""{"matchId":"{{matches[1]}}"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 5, RunsClient.Patience);
        AssertRecovered(consumer.Updates(ChannelNames.Timetable)[3], sent, 6);
        AssertRecovered(consumer.Updates(ChannelNames.Trading)[4], sent, 9);
        Assert.Equal(2, consumer.Updates(ChannelNames.Scoreboard).Count);
        Assert.Equal(3, consumer.Updates(ChannelNames.Incident).Count);

        AssertOutput(manifest, await LinesAsync(runId, "events"), matches);
        var recovered = (await LinesAsync(runId, "messages")).Where(line => line.GetProperty("msgType").GetInt32() == 5).ToArray();
        Assert.Equal("0,1,2,3,4,6,9", string.Join(',', recovered.Select(line => line.GetProperty("scriptIndex").GetInt32()).Order()));
        Assert.All(recovered, line => Assert.Equal(line.GetProperty("scriptIndex").GetInt32(), line.GetProperty("payload").GetProperty("sportId").GetInt32()));

        // The run is over: it holds no State for a request.
        (status, answer) = await RequestAsync(apiKey.ToString(), $$"""{"matchId":"{{matches[1]}}"}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertError(answer, "UNAVAILABLE_MATCH_ID");
    }

    [Fact]
    public async Task Request_OfAnotherKey_IsUnavailable_AndTheRunWithoutARequest_FailsAfterTheWaitTimeout()
    {
        var apiKey = Guid.NewGuid();
        var caseId = await RunsClient.LoadCaseAsync(_host, "recovery");
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString(), start = "now", waitTimeoutSeconds = 2 });
        var runId = run.GetProperty("runId").GetString();
        var match = (await WaitForRecoveryWaitAsync(runId)).GetProperty("matchIds")[0].GetString();

        var (status, answer) = await RequestAsync(Guid.NewGuid().ToString(), $$"""{"matchId":"{{match}}"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        AssertError(answer, "UNAVAILABLE_MATCH_ID");
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "failed", RunsClient.Patience);
        Assert.Equal("no recovery request", manifest.GetProperty("error").GetString());
        var wait = Assert.Single(manifest.GetProperty("summary").GetProperty("recoveryWaits").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, wait.GetProperty("requestedAt").ValueKind);
        var failedAfter = RunsClient.Instant(manifest, "finishedAt") - RunsClient.Instant(wait, "waitingAt");
        Assert.True(failedAfter >= TimeSpan.FromMilliseconds(2000 - 50), $"The run failed after {failedAfter}.");
    }

    /// <summary>The items a consumer received so far, by <c>sportId</c>.</summary>
    private static Dictionary<int, JsonElement> Items(FeedConsumer consumer) => FeedConsumer.Channels
        .SelectMany(channel => consumer.Updates(channel))
        .SelectMany(items => items.EnumerateArray())
        .ToDictionary(item => item.GetProperty("sportId").GetInt32());

    private static JsonObject WithoutMsgType(JsonElement item)
    {
        var fields = JsonObject.Create(item);
        fields.Remove("msgType");
        return fields;
    }

    private static void AssertError(JsonElement answer, string code)
    {
        Assert.Null(Error.Failure(answer));
        Assert.Equal(code, answer.GetProperty("code").GetString());
        Assert.NotEqual(string.Empty, answer.GetProperty("error").GetString());
    }

    private static void AssertCutSnapshot(FeedConsumer consumer, int trading)
    {
        Assert.Equal("0,6", string.Join(',', consumer.Snapshot(ChannelNames.Timetable).Select(item => item.GetProperty("sportId").GetInt32()).Order()));
        Assert.Equal(trading, Assert.Single(consumer.Snapshot(ChannelNames.Trading)).GetProperty("sportId").GetInt32());
        Assert.Empty(consumer.Snapshot(ChannelNames.Scoreboard));
        Assert.Empty(consumer.Snapshot(ChannelNames.Incident));
    }

    /// <summary>Asserts that each item equals the item last sent in every field but its <c>msgType</c>, which is 5.</summary>
    private static void AssertRecovered(JsonElement items, Dictionary<int, JsonElement> sent, params int[] sportIds)
    {
        Assert.Equal(sportIds, items.EnumerateArray().Select(item => item.GetProperty("sportId").GetInt32()));
        Assert.All(items.EnumerateArray(), item => Assert.Equal(5, item.GetProperty("msgType").GetInt32()));
        Assert.All(items.EnumerateArray(), item => Assert.Equal(
            WithoutMsgType(sent[item.GetProperty("sportId").GetInt32()]).ToJsonString(),
            WithoutMsgType(item).ToJsonString()));
    }

    private static void AssertOutput(JsonElement manifest, JsonElement[] events, string[] matches)
    {
        Assert.Null(RunManifest.Failure(manifest));
        var summary = manifest.GetProperty("summary");
        Assert.Equal(6, summary.GetProperty("snapshots").GetProperty("recovery").GetInt32());
        Assert.Equal(
            new[] { ("retentionEnd", 0), ("recoveryWait", 0), ("recoveryWait", 0) },
            summary.GetProperty("directives").EnumerateArray().Select(fired => (fired.GetProperty("directive").GetString(), fired.GetProperty("channels").GetArrayLength())));
        Assert.Equal(2, summary.GetProperty("recoveryWaits").GetArrayLength());
        Assert.All(
            summary.GetProperty("recoveryWaits").EnumerateArray(),
            wait => Assert.True(RunsClient.Instant(wait, "waitingAt") <= RunsClient.Instant(wait, "requestedAt"), wait.ToString()));

        Assert.All(events, line => Assert.Null(TimelineLine.Failure(line)));
        var kinds = events.Select(line => line.GetProperty("kind").GetString()).ToArray();
        Assert.All(
            events.Where(line => line.GetProperty("kind").GetString() == "directiveFired"),
            line => Assert.Equal(0, line.GetProperty("channels").GetArrayLength()));
        Assert.Equal("directiveFired", kinds[Array.IndexOf(kinds, "retentionEnded") - 1]);
        Assert.Equal(5, events[Array.IndexOf(kinds, "retentionEnded")].GetProperty("scriptIndex").GetInt32());
        Assert.Equal("directiveFired", kinds[Array.IndexOf(kinds, "recoveryWaiting") - 1]);
        Assert.Equal(8, events[Array.IndexOf(kinds, "recoveryWaiting")].GetProperty("scriptIndex").GetInt32());
        Assert.Equal(
            matches,
            events.Where(line => line.GetProperty("kind").GetString() == "recoveryRequested").Select(line => line.GetProperty("matchId").GetString()));
    }

    private async Task<JsonElement> WaitForRecoveryWaitAsync(string runId, int count = 1)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var manifest = await RunsClient.GetAsync(_host, runId);
            if (manifest.GetProperty("summary").TryGetProperty("recoveryWaits", out var waits) && waits.GetArrayLength() >= count)
            {
                return waits[count - 1];
            }

            Assert.True(watch.Elapsed < RunsClient.Patience, $"Run {runId} did not fire recoveryWait {count}: {manifest}");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
    }

    /// <summary>Waits until the timeline has the close of a number of connections: they receive no message after it.</summary>
    private async Task WaitForDisconnectedAsync(string runId, int count)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while ((await LinesAsync(runId, "events")).Count(line => line.GetProperty("kind").GetString() == "disconnected") < count)
        {
            Assert.True(watch.Elapsed < RunsClient.Patience, $"Run {runId} has no {count} closed connections.");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
    }

    private async Task<JsonElement[]> LinesAsync(string runId, string output)
    {
        var text = await _host.Client.GetStringAsync(new Uri($"/api/runs/{runId}/{output}", UriKind.Relative));
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }

    private async Task<(HttpStatusCode status, JsonElement body)> RequestAsync(string apiKey, string body, string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/feed/Recovery/v1/recovery-request", UriKind.Relative));
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        if (contentType is not null)
        {
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("ApiKey", apiKey);
        }

        using var response = await _host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0)
        {
            return (response.StatusCode, default);
        }

        using var document = JsonDocument.Parse(text);
        return (response.StatusCode, document.RootElement.Clone());
    }
}
