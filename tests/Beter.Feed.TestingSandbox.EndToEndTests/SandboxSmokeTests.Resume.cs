using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// The resume after a server drop, through the one container: case 1031 closes the
/// connections of the four hubs at a moment after which the match changes nothing, and the
/// sample consumer reconnects.
/// </summary>
public partial class SandboxSmokeTests
{
    private const int ConnectionSnapshot = 2;

    [Fact]
    public async Task SampleConsumer_DroppedInCase1031_Reconnects_AndReceivesTheOffsetsItHeldBeforeTheDrop()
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

            // The drop is 300 s into the case and nothing follows it for 80 s: 16 s at acceleration 5.
            using var created = await PostJson("/api/runs", $$"""{"caseId":1031,"apiKey":"{{apiKey}}","acceleration":5}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 2, RunPatience);
            }

            using var run = await GetJson($"/api/runs/{runId}");
            var fired = Assert.Single(run.RootElement.GetProperty("summary").GetProperty("directives").EnumerateArray());
            Assert.Equal("connectionDrop", fired.GetProperty("directive").GetString());

            foreach (var channel in Channels)
            {
                // The first snapshot was empty, so every ConnectionSnapshot item is the reconnect's.
                var items = sink.Items(channel);
                var held = items.TakeWhile(item => item.MsgType != ConnectionSnapshot).Select(item => item.Offset).ToArray();
                var snapshot = items.Where(item => item.MsgType == ConnectionSnapshot).Select(item => item.Offset).ToArray();

                Assert.NotEmpty(held);
                if (channel == ChannelNames.Incident)
                {
                    // Every incident once, each under the offset it was sent with before the drop.
                    Assert.Equal(held.Order(), snapshot.Order());
                }
                else
                {
                    // The latest State of the match, under the offset of the last message before the drop.
                    Assert.Equal(new[] { held[^1] }, snapshot);
                }
            }
        }
        finally
        {
            await Task.WhenAll(clients.Select(client => client.DisconnectAsync(CancellationToken.None)));
            if (runId is not null)
            {
                using var stop = await _sandbox.Client.PostAsync(new Uri($"/api/runs/{runId}/stop", UriKind.Relative), null);
            }
        }
    }
}
