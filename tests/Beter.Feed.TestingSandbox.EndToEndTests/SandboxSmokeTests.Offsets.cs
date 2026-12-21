using System.Collections;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Models.TradingInfos;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// The same State under another <c>msgType</c>, through the one container: case 1038 sends
/// the Prematch State of a match on the trading hub and, 30 s later, the switch to Live as a
/// MatchSnapshot with the offset and the timestamp of that State. The sample consumer
/// connects to the trading hub between the two.
/// </summary>
public partial class SandboxSmokeTests
{
    private const int MatchSnapshot = 4;
    private const int Prematch = 2;
    private const int Live = 1;

    [Fact]
    public async Task SampleConsumer_ConnectedToTradingAfterCase1038Starts_ReceivesTheStateAsItsSnapshot_AndAgainAsTheSwitchToLiveUnderTheSameOffset()
    {
        var apiKey = Guid.NewGuid();
        var sink = new RecordingSink();
        await using var services = ConsumerServices(sink, apiKey);
        var clients = ClientsOf(services);
        var timeTable = clients[0];
        using var timeout = new CancellationTokenSource(Patience);
        string? runId = null;

        try
        {
            // The run is created first and starts when the time_table hub connects. At
            // acceleration 1 the switch to Live is 30 s away: time enough to connect the rest.
            using var created = await PostJson("/api/runs", $$"""{"caseId":1038,"apiKey":"{{apiKey}}"}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            await timeTable.ConnectAsync(timeout.Token);
            await WaitUntilAsync(() => sink.EndedSnapshots(ChannelNames.Timetable) >= 1, Patience);

            // The trading Update at the start of the case goes out while no trading connection
            // is open: the run holds its markets before the trading hub connects.
            await TradingStatePlayedAsync(runId, Patience);

            await Task.WhenAll(clients.Skip(1).Select(client => client.ConnectAsync(timeout.Token)));
            var snapshot = Assert.Single(((IEnumerable)await sink.First(ChannelNames.Trading, HubMethods.OnUpdate, Patience)).OfType<TradingInfoModel>());
            Assert.True(
                snapshot.LineType.GetValueOrDefault() == Prematch,
                "The trading hub connected after the switch to Live, 30 s into the run: its snapshot is not the Prematch State.");
            await WaitUntilAsync(() => sink.Items(ChannelNames.Trading).Count >= 2, Patience + Patience);

            // The State as the snapshot of the connection, then the same State as the switch.
            var items = sink.Items(ChannelNames.Trading);
            Assert.Equal((ConnectionSnapshot, snapshot.Offset), items[0]);
            Assert.Equal((MatchSnapshot, snapshot.Offset), items[1]);
            Assert.Equal(ConnectionSnapshot, snapshot.MsgType);

            // Only the line and the message type differ: the timestamp says the State is the one held.
            var switched = sink.LastTrading[snapshot.Id];
            Assert.Equal(MatchSnapshot, switched.MsgType);
            Assert.Equal(Live, switched.LineType.GetValueOrDefault());
            Assert.Equal(snapshot.Offset, switched.Offset);
            Assert.Equal(snapshot.Timestamp, switched.Timestamp);
            Assert.Equal(snapshot.Markets.Count(), switched.Markets.Count());
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    /// <summary>Waits until a run holds a trading State with markets for its match: it has played one.</summary>
    private async Task TradingStatePlayedAsync(string runId, TimeSpan patience)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            using var run = await GetJson($"/api/runs/{runId}");
            if (run.RootElement.GetProperty("summary").TryGetProperty("matches", out var matches)
                && matches.ValueKind == JsonValueKind.Array
                && matches.EnumerateArray().Any(match =>
                    match.TryGetProperty("marketsByStatus", out var markets)
                    && markets.EnumerateObject().Sum(status => status.Value.GetInt32()) > 0))
            {
                return;
            }

            Assert.True(watch.Elapsed < patience, $"The run played no trading State within {patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }
}
