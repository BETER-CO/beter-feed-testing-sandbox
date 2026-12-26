using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// How a <c>connectionDrop</c> closes a connection, per transport, on a host with real TCP
/// connections: what arrives on the wire, how the connection ends for the client, and
/// whether a client with automatic reconnect comes back.
/// </summary>
public class ConnectionDropTransportTests : IClassFixture<KestrelSandboxHost>
{
    private const char RecordSeparator = '\u001e';

    /// <summary>The type of the close message in the SignalR hub protocol.</summary>
    private const int CloseMessageType = 7;

    private readonly KestrelSandboxHost _host;

    public ConnectionDropTransportTests(KestrelSandboxHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task ConnectionDrop_AtItsOffset_AbortsTheWebSocket_WithNoCloseMessage_AndTheTimelineNamesTheServer()
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("drop-at-offset", apiKey);

        var (records, closeStatus, error) = await ReadToTheEndAsync($"/{ChannelNames.Trading}?ApiKey={apiKey}");
        var events = await WaitForEventsAsync(runId, lines => lines.Any(line => Kind(line) == "disconnected"));
        await RunsClient.StopAsync(_host, runId);

        Assert.DoesNotContain(records, record => TypeOf(record) == CloseMessageType);
        Assert.Null(closeStatus);
        Assert.NotNull(error);
        var connected = Assert.Single(events, line => Kind(line) == "connected");
        var disconnected = Assert.Single(events, line => Kind(line) == "disconnected");
        Assert.Equal("server", disconnected.GetProperty("by").GetString());
        Assert.Equal(connected.GetProperty("connectionId").GetString(), disconnected.GetProperty("connectionId").GetString());
    }

    [Fact]
    public async Task ConnectionDrop_AfterTheSecondSnapshotBatch_AbortsTheWebSocket_AfterThatBatch_WithNoCloseMessage()
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("drop-mid-snapshot", apiKey);

        var (records, closeStatus, error) = await ReadToTheEndAsync($"/{ChannelNames.Trading}?ApiKey={apiKey}&snapshotBatchSize=1");
        await RunsClient.StopAsync(_host, runId);

        // Two batches of one match each, then nothing: no third batch, no empty array, no close message.
        var updates = records.Where(record => record.TryGetProperty("target", out var target) && target.GetString() == HubMethods.OnUpdate).ToArray();
        Assert.Equal(new[] { 1, 1 }, updates.Select(update => update.GetProperty("arguments")[0].GetArrayLength()));
        Assert.DoesNotContain(records, record => TypeOf(record) == CloseMessageType);
        Assert.Null(closeStatus);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    public async Task ConnectionDrop_EndsTheConnectionOfAClientWithoutReconnect_WithAnError(HttpTransportType transport)
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("drop-at-offset", apiKey);
        await using var connection = Connect(apiKey, transport, reconnects: false);
        var closed = ClosedOf(connection);

        await connection.StartAsync();
        var error = await closed.WaitAsync(RunsClient.Patience);
        await RunsClient.StopAsync(_host, runId);

        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    public async Task ConnectionDrop_IsAnErrorToAClientWithAutomaticReconnect_WhichReconnectsAndIsServedASnapshot(HttpTransportType transport)
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("drop-at-offset", apiKey);
        await using var connection = Connect(apiKey, transport, reconnects: true);
        var reconnecting = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = 0;
        connection.Reconnecting += exception =>
        {
            reconnecting.TrySetResult(exception);
            return Task.CompletedTask;
        };
        connection.On<JsonElement>(HubMethods.OnUpdate, items =>
        {
            if (items.GetArrayLength() == 0)
            {
                Interlocked.Increment(ref snapshots);
            }
        });

        await connection.StartAsync();
        var error = await reconnecting.Task.WaitAsync(RunsClient.Patience);
        var watch = Stopwatch.StartNew();
        while (Volatile.Read(ref snapshots) < 2)
        {
            Assert.True(watch.Elapsed < RunsClient.Patience, $"The {transport} connection ended {Volatile.Read(ref snapshots)} snapshots within {RunsClient.Patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        await RunsClient.StopAsync(_host, runId);

        Assert.NotNull(error);
        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Fact]
    public async Task ConnectionDrop_EndsALongPollingConnection_WithTheCloseMessageThatAllowsAReconnect_AndNoError()
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("drop-at-offset", apiKey);
        await using var connection = Connect(apiKey, HttpTransportType.LongPolling, reconnects: false);
        var closed = ClosedOf(connection);

        await connection.StartAsync();
        var error = await closed.WaitAsync(RunsClient.Patience);
        await RunsClient.StopAsync(_host, runId);

        Assert.Null(error);
    }

    [Fact]
    public async Task ConnectionDrop_OfAConnectionTheClientClosesWhileTheDropWaits_DoesNotFailTheRun()
    {
        var apiKey = Guid.NewGuid();
        var runId = await StartAsync("drop-at-offset", apiKey);
        await using var connection = Connect(apiKey, HttpTransportType.WebSockets, reconnects: false);
        await connection.StartAsync();

        // The directive is on the timeline when it fires, before the wait that precedes the abort.
        await WaitForEventsAsync(runId, lines => lines.Any(line => Kind(line) == "directiveFired"));
        await connection.StopAsync();
        await Task.Delay(HubConnections.Settle * 2);
        var manifest = await RunsClient.GetAsync(_host, runId);
        await RunsClient.StopAsync(_host, runId);

        Assert.Equal("playing", manifest.GetProperty("status").GetString());
    }

    private static string Kind(JsonElement line) => line.GetProperty("kind").GetString();

    private static int TypeOf(JsonElement record) => record.GetProperty("type").GetInt32();

    private static Task<Exception> ClosedOf(HubConnection connection)
    {
        var closed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += exception =>
        {
            closed.TrySetResult(exception);
            return Task.CompletedTask;
        };
        return closed.Task;
    }

    private HubConnection Connect(Guid apiKey, HttpTransportType transport, bool reconnects)
    {
        var builder = new HubConnectionBuilder()
            .WithUrl(new Uri(_host.Address, $"/{ChannelNames.Trading}?ApiKey={apiKey}"), options => options.Transports = transport);
        return reconnects ? builder.WithAutomaticReconnect().Build() : builder.Build();
    }

    private async Task<string> StartAsync(string fixture, Guid apiKey)
    {
        var caseId = await RunsClient.LoadCaseAsync(_host, fixture);
        var run = await RunsClient.StartAsync(_host, new { caseId, apiKey = apiKey.ToString() });
        return run.GetProperty("runId").GetString();
    }

    /// <summary>
    /// Speaks the JSON hub protocol on a WebSocket of its own and reads until the connection
    /// ends: every record received, the status of a close frame if one came, and the error the
    /// read ended with if none did.
    /// </summary>
    private async Task<(JsonElement[] records, WebSocketCloseStatus? closeStatus, WebSocketException error)> ReadToTheEndAsync(string pathAndQuery)
    {
        using var socket = new ClientWebSocket();
        using var patience = new CancellationTokenSource(RunsClient.Patience);
        var address = new UriBuilder(new Uri(_host.Address, pathAndQuery)) { Scheme = "ws" }.Uri;
        await socket.ConnectAsync(address, patience.Token);
        var handshake = Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}" + RecordSeparator);
        await socket.SendAsync(handshake, WebSocketMessageType.Text, endOfMessage: true, patience.Token);

        using var received = new MemoryStream();
        var buffer = new byte[16 * 1024];
        WebSocketCloseStatus? closeStatus = null;
        WebSocketException error = null;
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, patience.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    closeStatus = result.CloseStatus ?? WebSocketCloseStatus.Empty;
                    break;
                }

                received.Write(buffer, 0, result.Count);
            }
        }
        catch (WebSocketException exception)
        {
            error = exception;
        }

        // The first record is the answer to the handshake, which has no type. A record the end
        // of the connection cut has no separator after it and is left out.
        var text = Encoding.UTF8.GetString(received.ToArray());
        var records = text[..(text.LastIndexOf(RecordSeparator) + 1)]
            .Split(RecordSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(record => JsonDocument.Parse(record).RootElement.Clone())
            .ToArray();
        return (records, closeStatus, error);
    }

    private async Task<JsonElement[]> WaitForEventsAsync(string runId, Func<JsonElement[], bool> reached)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var text = await _host.Client.GetStringAsync(new Uri($"/api/runs/{runId}/events", UriKind.Relative));
            var events = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .ToArray();
            if (reached(events))
            {
                return events;
            }

            Assert.True(watch.Elapsed < RunsClient.Patience, $"The timeline of {runId} holds {string.Join(", ", events.Select(Kind))} after {RunsClient.Patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
    }
}
