using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// What a <c>connectionDrop</c> of the one container puts on the wire, read from a WebSocket
/// that speaks the JSON hub protocol itself: no SignalR close message, and an end of the
/// connection with an error. Case 1037 drops with <c>after</c>, case 1036 at <c>at</c>.
/// </summary>
public partial class SandboxSmokeTests
{
    private const char RecordSeparator = '\u001e';

    /// <summary>The type of the close message in the SignalR hub protocol.</summary>
    private const int CloseMessageType = 7;

    [Fact]
    public async Task WebSocket_CutInTheIncidentSnapshotOfCase1037_ReceivesItsOneBatchAndNoCloseMessage_AndEndsWithAnError()
    {
        const int batchSize = 5;
        var apiKey = Guid.NewGuid();
        string? runId = null;

        try
        {
            using var created = await PostJson("/api/runs", $$"""{"caseId":1037,"apiKey":"{{apiKey}}"}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            using var socket = await OpenAsync($"/{ChannelNames.Incident}?ApiKey={apiKey}&snapshotBatchSize={batchSize}");

            var (records, closeStatus, error) = await ReadToTheEndAsync(socket, Patience);
            var disconnected = await DisconnectedLinesAsync(runId, 1, Patience);

            var updates = records.Where(record => record.TryGetProperty("target", out var target) && target.GetString() == HubMethods.OnUpdate);
            Assert.Equal(new[] { batchSize }, updates.Select(update => update.GetProperty("arguments")[0].GetArrayLength()));
            Assert.DoesNotContain(records, record => record.GetProperty("type").GetInt32() == CloseMessageType);
            Assert.Null(closeStatus);
            Assert.NotNull(error);
            Assert.Equal("server", Assert.Single(disconnected).GetProperty("by").GetString());
        }
        finally
        {
            await EndAsync([], runId);
        }
    }

    [Fact]
    public async Task WebSocket_DroppedAtAnOffsetOfCase1036_ReceivesNoCloseMessage_AndEndsWithAnError()
    {
        var apiKey = Guid.NewGuid();
        string? runId = null;

        try
        {
            // Connected before the run, as the sample consumer of this case is. The first drop is
            // that of the incident hub, 120 s into the case: 12 s at acceleration 10.
            using var socket = await OpenAsync($"/{ChannelNames.Incident}?ApiKey={apiKey}");
            var reading = ReadToTheEndAsync(socket, RunPatience);
            using var created = await PostJson("/api/runs", $$"""{"caseId":1036,"apiKey":"{{apiKey}}","acceleration":10}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;

            var (records, closeStatus, error) = await reading;
            var disconnected = await DisconnectedLinesAsync(runId, 1, Patience);

            Assert.Contains(records, record => record.TryGetProperty("target", out var target) && target.GetString() == HubMethods.OnUpdate);
            Assert.DoesNotContain(records, record => record.GetProperty("type").GetInt32() == CloseMessageType);
            Assert.Null(closeStatus);
            Assert.NotNull(error);
            Assert.Equal("server", Assert.Single(disconnected).GetProperty("by").GetString());
        }
        finally
        {
            await EndAsync([], runId);
        }
    }

    /// <summary>
    /// Reads a WebSocket until the connection ends: every record of the hub protocol received,
    /// the status of a close frame if one came, and the error the read ended with if none did.
    /// </summary>
    private static async Task<(JsonElement[] records, WebSocketCloseStatus? closeStatus, WebSocketException? error)> ReadToTheEndAsync(ClientWebSocket socket, TimeSpan patience)
    {
        using var timeout = new CancellationTokenSource(patience);
        using var received = new MemoryStream();
        var buffer = new byte[64 * 1024];
        WebSocketCloseStatus? closeStatus = null;
        WebSocketException? error = null;
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, timeout.Token);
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

    /// <summary>Opens a WebSocket on a hub of the container and sends the handshake of the JSON hub protocol.</summary>
    private async Task<ClientWebSocket> OpenAsync(string pathAndQuery)
    {
        using var timeout = new CancellationTokenSource(Patience);
        var socket = new ClientWebSocket();
        try
        {
            var address = new UriBuilder(new Uri(_sandbox.BaseAddress, pathAndQuery)) { Scheme = "ws" }.Uri;
            await socket.ConnectAsync(address, timeout.Token);
            var handshake = Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}" + RecordSeparator);
            await socket.SendAsync(handshake, WebSocketMessageType.Text, endOfMessage: true, timeout.Token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Waits until the timeline of a run holds a number of <c>disconnected</c> lines and returns them.</summary>
    private async Task<JsonElement[]> DisconnectedLinesAsync(string runId, int count, TimeSpan patience)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var text = await _sandbox.Client.GetStringAsync(new Uri($"/api/runs/{runId}/events", UriKind.Relative));
            var disconnected = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(line => line.GetProperty("kind").GetString() == "disconnected")
                .ToArray();
            if (disconnected.Length >= count)
            {
                return disconnected;
            }

            Assert.True(watch.Elapsed < patience, $"The timeline of {runId} holds {disconnected.Length} of {count} disconnected line(s) within {patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }
}
