using System.Net;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// A match recovered on request through the one container, with the sample consumer: a hold
/// on the four hubs, the end of the retention inside it, a return whose snapshot lists the
/// match on time_table alone, then the recovery request the run waits for.
/// </summary>
public partial class SandboxSmokeTests
{
    private const int RecoverySnapshot = 5;

    /// <summary>One match on the four channels, changed on trading inside the hold. The recoveryWait is the last entry.</summary>
    private const string RecoveringCase = """
        {
          "version": "1.0.0",
          "description": "End-to-end test: a connectionHold on the four channels with a retentionEnd inside it, the release, and a recoveryWait as the last entry.",
          "class": "connect-state",
          "tags": ["connect-state"],
          "terminal": "Finished",
          "script": [
            { "at": 0, "channel": "time_table", "messageType": "time_table", "value": [ { "id": "match-r", "sportId": 0, "status": 2, "startDate": "2024-07-12T15:50:00Z", "timestamp": 1720799400000, "msgType": 1, "offset": 900 } ] },
            { "at": 0, "channel": "trading", "messageType": "trading", "value": [ { "id": "match-r", "sportId": 1, "markets": [], "timestamp": 1720799400000, "msgType": 1, "offset": 901 } ] },
            { "at": 0, "channel": "scoreboard", "messageType": "scoreboard", "value": [ { "id": "match-r", "sportId": 2, "stage": 2, "timestamp": 1720799400000, "msgType": 1, "offset": 902 } ] },
            { "at": 0, "channel": "incident", "messageType": "incident", "value": [ { "id": "match-r", "sportId": 3, "index": 1, "type": "1029", "date": "2024-07-12T15:50:00Z", "msgType": 1, "offset": 903 } ] },
            { "at": 100, "channel": "incident", "messageType": "incident", "value": [ { "id": "match-r", "sportId": 4, "index": 2, "type": "1", "date": "2024-07-12T15:50:00.100Z", "msgType": 1, "offset": 904 } ] },
            { "at": 2000, "directive": "connectionHold", "channels": ["time_table", "trading", "scoreboard", "incident"] },
            { "at": 3000, "channel": "trading", "messageType": "trading", "value": [ { "id": "match-r", "sportId": 6, "markets": [], "timestamp": 1720799403000, "msgType": 1, "offset": 905 } ] },
            { "at": 3500, "directive": "retentionEnd" },
            { "at": 4000, "directive": "connectionRelease", "channels": ["time_table", "trading", "scoreboard", "incident"] },
            { "at": 5000, "directive": "recoveryWait" }
          ]
        }
        """;

    [Fact]
    public async Task SampleConsumer_BackAfterTheRetentionEnd_FindsTheMatchOnTimeTableAlone_AndReceivesItsStateOnRequest()
    {
        var apiKey = Guid.NewGuid();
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

            runId = await StartRecoveringCaseAsync(apiKey, waitTimeoutSeconds: 60);
            var matchId = await RecoveryWaitAsync(runId);
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 2, Patience);
            }

            // The snapshot of the return: the match on time_table, nothing of it on the other three.
            Assert.Equal($"1,{ConnectionSnapshot}", MsgTypes(sink, ChannelNames.Timetable));
            Assert.Equal("1", MsgTypes(sink, ChannelNames.Trading));
            Assert.Equal("1", MsgTypes(sink, ChannelNames.Scoreboard));
            Assert.Equal("1,1", MsgTypes(sink, ChannelNames.Incident));

            Assert.Equal((HttpStatusCode.OK, "SUCCESS"), await RequestRecoveryAsync(apiKey, matchId));
            await WaitForCompletedAsync(runId, RunPatience);

            await WaitUntilAsync(() => sink.Items(ChannelNames.Timetable).Count >= 3, Patience);
            await WaitUntilAsync(() => sink.Items(ChannelNames.Trading).Count >= 2, Patience);
            await WaitUntilAsync(() => sink.Items(ChannelNames.Scoreboard).Count >= 2, Patience);
            await WaitUntilAsync(() => sink.Items(ChannelNames.Incident).Count >= 4, Patience);
            Assert.Equal((RecoverySnapshot, sink.Items(ChannelNames.Timetable)[0].Offset), sink.Items(ChannelNames.Timetable)[2]);
            Assert.Equal((RecoverySnapshot, sink.Items(ChannelNames.Scoreboard)[0].Offset), sink.Items(ChannelNames.Scoreboard)[1]);
            Assert.Equal(sink.Items(ChannelNames.Incident).Take(2).Select(item => (RecoverySnapshot, item.Offset)), sink.Items(ChannelNames.Incident).Skip(2));

            // The State of the hold, which the consumer has not seen before.
            Assert.Equal(new (int?, int)[] { (6, RecoverySnapshot) }, sink.TradingUpdates[^1]);

            using var run = await GetJson($"/api/runs/{runId}");
            var summary = run.RootElement.GetProperty("summary");
            Assert.Equal(4, summary.GetProperty("snapshots").GetProperty("recovery").GetInt32());
            var wait = Assert.Single(summary.GetProperty("recoveryWaits").EnumerateArray());
            Assert.Equal(9, wait.GetProperty("scriptIndex").GetInt32());
            Assert.True(Instant(wait, "waitingAt") <= Instant(wait, "requestedAt"), wait.ToString());
            var kinds = await TimelineKindsAsync(runId);
            Assert.True(
                Array.IndexOf(kinds, "retentionEnded") < Array.IndexOf(kinds, "recoveryWaiting")
                && Array.IndexOf(kinds, "recoveryWaiting") < Array.IndexOf(kinds, "recoveryRequested"),
                string.Join(", ", kinds));

            // The run is over, and the match with it.
            Assert.Equal((HttpStatusCode.BadRequest, "UNAVAILABLE_MATCH_ID"), await RequestRecoveryAsync(apiKey, matchId));
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    [Fact]
    public async Task Run_InARecoveryWait_WithoutARequest_Fails()
    {
        var runId = await StartRecoveringCaseAsync(Guid.NewGuid(), waitTimeoutSeconds: 2, start: "now");
        await RecoveryWaitAsync(runId);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            using var run = await GetJson($"/api/runs/{runId}");
            if (run.RootElement.GetProperty("status").GetString() != "playing")
            {
                Assert.Equal("failed", run.RootElement.GetProperty("status").GetString());
                Assert.Equal("no recovery request", run.RootElement.GetProperty("error").GetString());
                return;
            }

            Assert.True(watch.Elapsed < Patience, $"Run {runId} still plays: {run.RootElement}");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private static string MsgTypes(RecordingSink sink, string channel) => string.Join(',', sink.Items(channel).Select(item => item.MsgType));

    private async Task<string> StartRecoveringCaseAsync(Guid apiKey, int waitTimeoutSeconds, string start = "onConnect")
    {
        using var loaded = await PostJson("/api/cases", RecoveringCase);
        var caseId = loaded.RootElement.GetProperty("caseId").GetInt32();
        using var created = await PostJson(
            "/api/runs",
            $$"""{"caseId":{{caseId}},"apiKey":"{{apiKey}}","waitTimeoutSeconds":{{waitTimeoutSeconds}},"start":"{{start}}"}""");
        return created.RootElement.GetProperty("runId").GetString()!;
    }

    /// <summary>Waits until a run stands in its recoveryWait and returns the one match it names.</summary>
    private async Task<string> RecoveryWaitAsync(string runId)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            using var run = await GetJson($"/api/runs/{runId}");
            if (run.RootElement.GetProperty("summary").TryGetProperty("recoveryWaits", out var waits))
            {
                Assert.Equal(JsonValueKind.Null, waits[0].GetProperty("requestedAt").ValueKind);
                return Assert.Single(waits[0].GetProperty("matchIds").EnumerateArray()).GetString()!;
            }

            Assert.True(watch.Elapsed < Patience, $"Run {runId} fired no recoveryWait: {run.RootElement}");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private async Task<(HttpStatusCode status, string? code)> RequestRecoveryAsync(Guid apiKey, string matchId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/feed/Recovery/v1/recovery-request", UriKind.Relative));
        request.Headers.Add("ApiKey", apiKey.ToString());
        request.Content = new StringContent($$"""{"matchId":"{{matchId}}"}""", System.Text.Encoding.UTF8, "application/json");
        using var response = await _sandbox.Client.SendAsync(request);
        using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, answer.RootElement.GetProperty("code").GetString());
    }
}
