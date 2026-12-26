using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Description;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.UnitTests.Api;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using LateApexEarlySpeed.Json.Schema;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// A <c>connectionHold</c> and its <c>connectionRelease</c> on a host with real TCP
/// connections: what a connect of the held key receives while the hold lasts, what the
/// consumer that comes back is served, and what the run reports. The cases are those of
/// <c>Fixtures/runs</c>.
/// </summary>
public class ConnectionHoldTests : IClassFixture<KestrelSandboxHost>
{
    private static readonly JsonValidator RunManifest =
        new(ContractResources.LoadSchemas()["../schemas/run-output/v1/run.schema.json"].ToJsonString());

    private static readonly JsonValidator TimelineLine =
        new(ContractResources.LoadSchemas()["../schemas/run-output/v1/event.schema.json"].ToJsonString());

    private readonly KestrelSandboxHost _host;

    public ConnectionHoldTests(KestrelSandboxHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task ConnectionHold_PlaysItsStretchToNoOne_AndTheConsumerThatReturnsAfterTheReleaseIsServedTheStateOfThatStretch_ThenTheNextMessage()
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("hold", apiKey);
        await using var trading = Connect(ChannelNames.Trading, apiKey, reconnects: true);
        await using var scoreboard = Connect(ChannelNames.Scoreboard, apiKey, reconnects: true);
        var (updates, reconnecting) = (Updates(trading), 0);
        scoreboard.Reconnecting += _ =>
        {
            Interlocked.Increment(ref reconnecting);
            return Task.CompletedTask;
        };

        await trading.StartAsync();
        await scoreboard.StartAsync();
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "completed", RunsClient.Patience);
        await WaitForAsync(() => Task.FromResult(updates.Count >= 5), "trading delivered 5 updates");
        var events = await EventsAsync(runId);

        // The empty connect snapshot and entry 0; then nothing of the hold; then the snapshot of the return and the entry after the release.
        var received = updates.ToArray();
        Assert.Equal(new[] { 0, 2, 1, 0, 1 }, received.Select(items => items.GetArrayLength()));
        Assert.Equal(new[] { (0, 1), (100, 1) }, received[1].EnumerateArray().Select(Item));
        Assert.Equal((2, 2), Item(received[2][0]));
        Assert.Equal((5, 1), Item(received[4][0]));
        Assert.Equal(received[1][0].GetProperty("id").GetString(), received[2][0].GetProperty("id").GetString());

        // The hub the hold does not name keeps its connection.
        Assert.Equal(0, Volatile.Read(ref reconnecting));
        Assert.Equal(HubConnectionState.Connected, scoreboard.State);

        Assert.Null(RunManifest.Failure(manifest));
        var summary = manifest.GetProperty("summary");
        Assert.Equal(
            new[] { "connectionHold", "connectionRelease" },
            summary.GetProperty("directives").EnumerateArray().Select(fired => fired.GetProperty("directive").GetString()));
        var hold = Assert.Single(summary.GetProperty("connectionHolds").EnumerateArray());
        Assert.Equal(1, hold.GetProperty("scriptIndex").GetInt32());
        Assert.Equal(new[] { "trading" }, hold.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()));
        var (heldAt, releasedAt, returnedAt) = (RunsClient.Instant(hold, "heldAt"), RunsClient.Instant(hold, "releasedAt"), RunsClient.Instant(hold, "returnedAt"));
        Assert.True(heldAt < releasedAt && releasedAt <= returnedAt, $"held {heldAt:O}, released {releasedAt:O}, returned {returnedAt:O}");

        // The clock stood still from the release to the return: the entry 1 s after the release carries a time 1 s after the return.
        Assert.InRange(received[4][0].GetProperty("timestamp").GetInt64() - returnedAt.ToUnixTimeMilliseconds(), 1000 - 3, 1000 + 3);

        // The timeline: both lines after their directiveFired, the close by the server, and no line of a refused connect.
        Assert.All(events, line => Assert.Null(TimelineLine.Failure(line)));
        var kinds = events.Select(Kind).ToArray();
        var held = Array.IndexOf(kinds, "connectionHeld");
        var released = Array.IndexOf(kinds, "connectionReleased");
        Assert.True(held > 0 && released > held, string.Join(", ", kinds));
        Assert.Equal(("directiveFired", "directiveFired"), (kinds[held - 1], kinds[released - 1]));
        Assert.Equal(1, events[held].GetProperty("scriptIndex").GetInt32());
        Assert.Equal(4, events[released].GetProperty("scriptIndex").GetInt32());
        Assert.Equal(3, kinds.Count(kind => kind == "connected"));
        Assert.DoesNotContain("connected", kinds[held..released]);
        var disconnected = Assert.Single(events, line => Kind(line) == "disconnected");
        Assert.Equal("server", disconnected.GetProperty("by").GetString());
    }

    [Fact]
    public async Task ConnectionHold_RefusesEveryConnectOfTheKeyOnTheHeldHub_WithNoHttpAnswer_AndNoOther_UntilItsRunEnds()
    {
        var (apiKey, other) = (Guid.NewGuid(), Guid.NewGuid());
        var runId = await StartAsync("hold-open", apiKey);
        await using var trading = Connect(ChannelNames.Trading, apiKey, reconnects: false);
        var closed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        trading.Closed += exception =>
        {
            closed.TrySetResult(exception);
            return Task.CompletedTask;
        };

        await trading.StartAsync();
        var error = await closed.Task.WaitAsync(RunsClient.Patience);
        var manifest = await RunsClient.GetAsync(_host, runId);

        // The hold closes as a connectionDrop does, and the manifest shows it open.
        Assert.NotNull(error);
        var hold = Assert.Single(manifest.GetProperty("summary").GetProperty("connectionHolds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, hold.GetProperty("releasedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, hold.GetProperty("returnedAt").ValueKind);

        // No HTTP answer: the negotiate request, by query and by header, the versioned path and the WebSocket request.
        await Assert.ThrowsAsync<HttpRequestException>(() => NegotiateAsync($"/{ChannelNames.Trading}/negotiate?negotiateVersion=1&ApiKey={apiKey}"));
        await Assert.ThrowsAsync<HttpRequestException>(() => NegotiateAsync($"/{ChannelNames.Trading}/negotiate?negotiateVersion=1", apiKey));
        await Assert.ThrowsAsync<HttpRequestException>(() => NegotiateAsync($"/v1/{ChannelNames.Trading}/negotiate?negotiateVersion=1&ApiKey={apiKey}"));
        using (var socket = new ClientWebSocket())
        {
            var address = new UriBuilder(new Uri(_host.Address, $"/{ChannelNames.Trading}?ApiKey={apiKey}")) { Scheme = "ws" }.Uri;
            await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(address, CancellationToken.None));
        }

        await using (var again = Connect(ChannelNames.Trading, apiKey, reconnects: false))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => again.StartAsync());
        }

        // Another key on the held hub, and the key on another hub, are served.
        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync($"/{ChannelNames.Trading}/negotiate?negotiateVersion=1&ApiKey={other}"));
        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync($"/{ChannelNames.Scoreboard}/negotiate?negotiateVersion=1&ApiKey={apiKey}"));
        await using var elsewhere = Connect(ChannelNames.Scoreboard, apiKey, reconnects: false);
        await elsewhere.StartAsync();

        // A refused connect leaves no line; the served one has its own.
        JsonElement[] events = [];
        await WaitForAsync(
            async () => (events = await EventsAsync(runId)).Count(line => Kind(line) == "connected") >= 2,
            "the connection on scoreboard is on the timeline");
        Assert.Contains(events, line => Kind(line) == "connectionHeld");
        Assert.Equal(
            new[] { ChannelNames.Trading, ChannelNames.Scoreboard },
            events.Where(line => Kind(line) == "connected").Select(line => line.GetProperty("channel").GetString()));
        Assert.Equal(HubConnectionState.Connected, elsewhere.State);

        // A hold its run leaves open ends with the run.
        await RunsClient.StopAsync(_host, runId);
        Assert.Equal(HttpStatusCode.OK, await NegotiateAsync($"/{ChannelNames.Trading}/negotiate?negotiateVersion=1&ApiKey={apiKey}"));
    }

    [Fact]
    public async Task Run_WhoseConsumerDoesNotReturnAfterARelease_FailsAfterTheWaitTimeout()
    {
        var apiKey = Guid.NewGuid();
        var caseId = await RunsClient.LoadCaseAsync(_host, "hold");
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString(), waitTimeoutSeconds = 1 });
        var runId = run.GetProperty("runId").GetString();
        await using var trading = Connect(ChannelNames.Trading, apiKey, reconnects: false);

        await trading.StartAsync();
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "failed", RunsClient.Patience);

        Assert.Equal(RunPlayer.NoConnectionReturned, manifest.GetProperty("error").GetString());
        var hold = Assert.Single(manifest.GetProperty("summary").GetProperty("connectionHolds").EnumerateArray());
        Assert.Equal(JsonValueKind.String, hold.GetProperty("releasedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, hold.GetProperty("returnedAt").ValueKind);
        var failedAfter = RunsClient.Instant(manifest, "finishedAt") - RunsClient.Instant(hold, "releasedAt");
        Assert.InRange(failedAfter.TotalMilliseconds, 1000 - 50, 1000 + 2000);
        Assert.Equal("runFailed", Kind((await EventsAsync(runId))[^1]));
    }

    private static string Kind(JsonElement line) => line.GetProperty("kind").GetString();

    private static (int sportId, int msgType) Item(JsonElement item) =>
        (item.GetProperty("sportId").GetInt32(), item.GetProperty("msgType").GetInt32());

    private static ConcurrentQueue<JsonElement> Updates(HubConnection connection)
    {
        var updates = new ConcurrentQueue<JsonElement>();
        connection.On<JsonElement>(HubMethods.OnUpdate, updates.Enqueue);
        return updates;
    }

    private static async Task WaitForAsync(Func<Task<bool>> met, string waited)
    {
        var watch = Stopwatch.StartNew();
        while (!await met())
        {
            Assert.True(watch.Elapsed < RunsClient.Patience, $"Not within {RunsClient.Patience}: {waited}.");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    private HubConnection Connect(string channel, Guid apiKey, bool reconnects)
    {
        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(_host.Address, $"/{channel}?ApiKey={apiKey}"), options => options.Transports = HttpTransportType.WebSockets);
        return reconnects ? builder.WithAutomaticReconnect(new FixedDelay()).Build() : builder.Build();
    }

    private async Task<HttpStatusCode> NegotiateAsync(string pathAndQuery, Guid? header = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(pathAndQuery, UriKind.Relative));
        if (header is { } apiKey)
        {
            request.Headers.Add("ApiKey", apiKey.ToString());
        }

        using var response = await _host.Client.SendAsync(request);
        return response.StatusCode;
    }

    private async Task<string> StartAsync(string fixture, Guid apiKey)
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, fixture);
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        return run.GetProperty("runId").GetString();
    }

    private async Task<JsonElement[]> EventsAsync(string runId)
    {
        var text = await _host.Client.GetStringAsync(new Uri($"/api/runs/{runId}/events", UriKind.Relative));
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }

    /// <summary>Reconnects every 100 ms, without end, as the sample consumer does at its own interval.</summary>
    private sealed class FixedDelay : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) => TimeSpan.FromMilliseconds(100);
    }
}
