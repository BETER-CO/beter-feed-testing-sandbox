using System.Net;
using System.Text;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Description;
using Beter.Feed.TestingSandbox.Server.UnitTests.Api;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using LateApexEarlySpeed.Json.Schema;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// <c>POST /feed/Recovery/v1/recovery-request</c> on a host: its refusals, and what a served
/// request delivers, before and after a <c>retentionEnd</c>, while the run stands in a
/// <c>recoveryWait</c> and while it plays. The case is <c>recovery</c> of <c>Fixtures/runs</c>.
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

    [Fact]
    public async Task Request_InARecoveryWait_DeliversTheKeptStateOfAMatchUnderRetentionEnd_AsMsgType5_AndTheRunGoesOn()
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
        var offsets = FeedConsumer.Channels
            .SelectMany(channel => consumer.Updates(channel))
            .SelectMany(items => items.EnumerateArray())
            .ToDictionary(item => item.GetProperty("sportId").GetInt32(), Offset);
        var matches = wait.GetProperty("matchIds").EnumerateArray().Select(id => id.GetString()).ToArray();
        Assert.Equal(consumer.Updates(ChannelNames.Timetable).Select(items => items[0].GetProperty("id").GetString()), matches);

        // A connect after the retentionEnd: the first match on time_table alone, the second everywhere.
        await using (var returned = await FeedConsumer.ConnectAsync(_host, apiKey))
        {
            AssertCutSnapshot(returned);
        }

        var (status, answer) = await RequestAsync(apiKey.ToString().ToUpperInvariant(), $$"""{"matchId":"{{matches[0]}}"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""{"code":"SUCCESS"}""", answer.GetRawText());
        await consumer.WaitForUpdatesAsync(ChannelNames.Timetable, 3, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 3, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Scoreboard, 2, RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Incident, 3, RunsClient.Patience);
        AssertRecovered(consumer.Updates(ChannelNames.Timetable)[2], offsets, 0);
        AssertRecovered(consumer.Updates(ChannelNames.Trading)[2], offsets, 1);
        AssertRecovered(consumer.Updates(ChannelNames.Scoreboard)[1], offsets, 2);
        AssertRecovered(consumer.Updates(ChannelNames.Incident)[2], offsets, 3, 4);

        // The state is as it was: the match stays out of a later connect snapshot.
        await using (var later = await FeedConsumer.ConnectAsync(_host, apiKey))
        {
            AssertCutSnapshot(later);
        }

        // An ordinary match, while the script clock runs: the channels that hold nothing of it receive nothing.
        (status, _) = await RequestAsync(apiKey.ToString(), $$"""{"matchId":"{{matches[1]}}"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        await consumer.WaitForUpdatesAsync(ChannelNames.Trading, 5, RunsClient.Patience);
        AssertRecovered(consumer.Updates(ChannelNames.Timetable)[3], offsets, 6);
        AssertRecovered(consumer.Updates(ChannelNames.Trading)[3], offsets, 7);
        Assert.Equal(2, consumer.Updates(ChannelNames.Scoreboard).Count);
        Assert.Equal(3, consumer.Updates(ChannelNames.Incident).Count);

        AssertOutput(manifest, await LinesAsync(runId, "events"), matches);
        var recovered = (await LinesAsync(runId, "messages")).Where(line => line.GetProperty("msgType").GetInt32() == 5).ToArray();
        Assert.Equal("0,1,2,3,4,6,7", string.Join(',', recovered.Select(line => line.GetProperty("scriptIndex").GetInt32()).Order()));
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
        Assert.InRange(failedAfter.TotalMilliseconds, 2000 - 50, 2000 + 2000);
    }

    private static long Offset(JsonElement item) => item.GetProperty("offset").GetInt64();

    private static void AssertError(JsonElement answer, string code)
    {
        Assert.Null(Error.Failure(answer));
        Assert.Equal(code, answer.GetProperty("code").GetString());
        Assert.NotEqual(string.Empty, answer.GetProperty("error").GetString());
    }

    private static void AssertCutSnapshot(FeedConsumer consumer)
    {
        Assert.Equal("0,6", string.Join(',', consumer.Snapshot(ChannelNames.Timetable).Select(item => item.GetProperty("sportId").GetInt32()).Order()));
        Assert.Equal(7, Assert.Single(consumer.Snapshot(ChannelNames.Trading)).GetProperty("sportId").GetInt32());
        Assert.Empty(consumer.Snapshot(ChannelNames.Scoreboard));
        Assert.Empty(consumer.Snapshot(ChannelNames.Incident));
    }

    private static void AssertRecovered(JsonElement items, Dictionary<int, long> offsets, params int[] sportIds)
    {
        Assert.Equal(sportIds, items.EnumerateArray().Select(item => item.GetProperty("sportId").GetInt32()));
        Assert.All(items.EnumerateArray(), item => Assert.Equal(5, item.GetProperty("msgType").GetInt32()));
        Assert.Equal(sportIds.Select(sportId => offsets[sportId]), items.EnumerateArray().Select(Offset));
    }

    private static void AssertOutput(JsonElement manifest, JsonElement[] events, string[] matches)
    {
        Assert.Null(RunManifest.Failure(manifest));
        var summary = manifest.GetProperty("summary");
        Assert.Equal(6, summary.GetProperty("snapshots").GetProperty("recovery").GetInt32());
        Assert.Equal(
            new[] { ("retentionEnd", 0), ("recoveryWait", 0) },
            summary.GetProperty("directives").EnumerateArray().Select(fired => (fired.GetProperty("directive").GetString(), fired.GetProperty("channels").GetArrayLength())));
        var wait = Assert.Single(summary.GetProperty("recoveryWaits").EnumerateArray());
        Assert.True(RunsClient.Instant(wait, "waitingAt") <= RunsClient.Instant(wait, "requestedAt"), wait.ToString());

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

    private async Task<JsonElement> WaitForRecoveryWaitAsync(string runId)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var manifest = await RunsClient.GetAsync(_host, runId);
            if (manifest.GetProperty("summary").TryGetProperty("recoveryWaits", out var waits))
            {
                return waits[0];
            }

            Assert.True(watch.Elapsed < RunsClient.Patience, $"Run {runId} fired no recoveryWait: {manifest}");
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

    private async Task<(HttpStatusCode status, JsonElement body)> RequestAsync(string apiKey, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/feed/Recovery/v1/recovery-request", UriKind.Relative));
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("ApiKey", apiKey);
        }

        using var response = await _host.Client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }
}
