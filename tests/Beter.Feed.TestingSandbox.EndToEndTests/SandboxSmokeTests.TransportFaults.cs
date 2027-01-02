using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Consumer.Clients;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// The transport fault cases through the one container, each with the sample consumer:
/// case 1035 stops the heartbeats of the trading hub alone, case 5 those of all four hubs,
/// case 1036 closes the connections of three hubs one at a time, and case 1037 closes the
/// first connection of the incident hub in the middle of its snapshot.
/// </summary>
public partial class SandboxSmokeTests
{
    /// <summary>A heartbeat a hub is sending when its silence begins can still arrive; the one after it does not.</summary>
    private static readonly TimeSpan HeartbeatInFlight = TimeSpan.FromSeconds(6);

    [Fact]
    public async Task SampleConsumer_InCase1035_ReceivesNoTradingHeartbeatDuringTheSilence_WhileTheOtherHubsBeat()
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

            // The silence is 120 s to 180 s into the case: 40 s to 60 s at acceleration 3, the highest the case accepts.
            using var created = await PostJson("/api/runs", $$"""{"caseId":1035,"apiKey":"{{apiKey}}","acceleration":3}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            var stopped = await DirectivesFiredAsync(runId, 1, RunPatience);
            var resumed = await DirectivesFiredAsync(runId, 2, RunPatience);
            await WaitUntilAsync(() => sink.Heartbeats(ChannelNames.Trading).Any(arrival => arrival > resumed), Patience);

            using var run = await GetJson($"/api/runs/{runId}");
            var fired = run.RootElement.GetProperty("summary").GetProperty("directives").EnumerateArray().ToArray();
            Assert.Equal(new[] { "heartbeatStop", "heartbeatResume" }, fired.Select(directive => directive.GetProperty("directive").GetString()));
            Assert.All(fired, directive => Assert.Equal(
                new[] { ChannelNames.Trading },
                directive.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString())));

            // Both instants were seen by polling, so each lies a little after its directive fired: the
            // window between them, less the heartbeat in flight and the lag of the poll, is silence.
            var from = stopped + HeartbeatInFlight;
            var to = resumed - TimeSpan.FromSeconds(3);
            Assert.True(to - from >= TimeSpan.FromSeconds(8), $"The silence seen lasted {resumed - stopped}.");
            Assert.DoesNotContain(sink.Heartbeats(ChannelNames.Trading), arrival => arrival > from && arrival < to);
            foreach (var channel in Channels.Where(channel => channel != ChannelNames.Trading))
            {
                Assert.Contains(sink.Heartbeats(channel), arrival => arrival > from && arrival < to);
                Assert.True(
                    sink.Heartbeats(channel).Count(arrival => arrival > stopped && arrival < resumed) >= 3,
                    $"The {channel} hub sent fewer than three heartbeats while the trading hub was silent.");
            }

            // The trading hub is silent in its heartbeats only: the messages of the match still arrive on it.
            Assert.Contains(sink.UpdateArrivals(ChannelNames.Trading), arrival => arrival > stopped && arrival < resumed);
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    [Fact]
    public async Task SampleConsumer_InCase5AtItsHighestAcceleration_ReceivesNoHeartbeatOnAnyHubForThreeMissedHeartbeats()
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
                await WaitUntilAsync(() => sink.Heartbeats(channel).Count >= 1, Patience);
            }

            // The silence is 60 s to 120 s into the case. At the highest acceleration the case accepts
            // it is the shortest the case can play: 20 s of real time at 3.
            using var caseFile = await GetJson("/api/cases/5");
            var acceleration = caseFile.RootElement.GetProperty("maxAcceleration").GetInt32();
            using var created = await PostJson("/api/runs", $$"""{"caseId":5,"apiKey":"{{apiKey}}","acceleration":{{acceleration}}}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            var stopped = await DirectivesFiredAsync(runId, 1, RunPatience);
            var resumed = await DirectivesFiredAsync(runId, 2, RunPatience);
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.Heartbeats(channel).Any(arrival => arrival > resumed), Patience);
            }

            using var run = await GetJson($"/api/runs/{runId}");
            var fired = run.RootElement.GetProperty("summary").GetProperty("directives").EnumerateArray().ToArray();
            Assert.Equal(new[] { "heartbeatStop", "heartbeatResume" }, fired.Select(directive => directive.GetProperty("directive").GetString()));
            Assert.All(fired, directive => Assert.Equal(
                Channels.Order(),
                directive.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString()).Order()));

            // The sandbox withheld the heartbeats for three intervals of 5 s or more, by its own clock.
            var firedAt = fired
                .Select(directive => DateTimeOffset.Parse(directive.GetProperty("at").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();
            Assert.True(
                firedAt[1] - firedAt[0] >= TimeSpan.FromSeconds(15),
                $"The resume fired {firedAt[1] - firedAt[0]} after the stop at acceleration {acceleration}.");

            // The silence of a hub is the time between the two heartbeats around the middle of the
            // window seen by polling: nothing arrived between them, whatever the lag of the poll.
            var middle = stopped + ((resumed - stopped) / 2);
            foreach (var channel in Channels)
            {
                var arrivals = sink.Heartbeats(channel);
                var silence = arrivals.First(arrival => arrival > middle) - arrivals.Last(arrival => arrival < middle);
                Assert.True(
                    silence >= TimeSpan.FromSeconds(15),
                    $"The {channel} hub was silent for {silence} at acceleration {acceleration}, less than three missed heartbeats.");
            }

            // The hubs are silent in their heartbeats only: a message of the match still arrives on
            // each of the three hubs the case names.
            Assert.All(
                new[] { ChannelNames.Trading, ChannelNames.Scoreboard, ChannelNames.Incident },
                channel => Assert.Contains(sink.UpdateArrivals(channel), arrival => arrival > stopped && arrival < resumed));
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    [Fact]
    public async Task SampleConsumer_DroppedHubByHubInCase1036_Reconnects_AndIsServedASnapshotOnEachDroppedHub()
    {
        var apiKey = Guid.NewGuid();
        var sink = new RecordingSink();
        await using var services = ConsumerServices(sink, apiKey);
        var clients = ClientsOf(services);
        using var timeout = new CancellationTokenSource(Patience);
        string[] dropped = [ChannelNames.Incident, ChannelNames.Timetable, ChannelNames.Trading];
        string? runId = null;

        try
        {
            // Connected before the run, the consumer ends an empty snapshot on every hub.
            await Task.WhenAll(clients.Select(client => client.ConnectAsync(timeout.Token)));
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 1, Patience);
            }

            // The drops are 120 s, 145 s and 450 s into a case of 602 s: at acceleration 10 the run
            // still plays for 15 s after the last of them, so the reconnect finds its match.
            using var created = await PostJson("/api/runs", $$"""{"caseId":1036,"apiKey":"{{apiKey}}","acceleration":10}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            foreach (var channel in dropped)
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 2, RunPatience);
            }

            using var run = await GetJson($"/api/runs/{runId}");
            var fired = run.RootElement.GetProperty("summary").GetProperty("directives").EnumerateArray().ToArray();
            Assert.All(fired, directive => Assert.Equal("connectionDrop", directive.GetProperty("directive").GetString()));
            Assert.Equal(dropped, fired.Select(directive => Assert.Single(directive.GetProperty("channels").EnumerateArray()).GetString()));

            // The scoreboard hub was never closed: one snapshot, the empty one of the connect.
            Assert.Equal(1, sink.EndedSnapshots(ChannelNames.Scoreboard));
            Assert.DoesNotContain(sink.Items(ChannelNames.Scoreboard), item => item.MsgType == ConnectionSnapshot);

            foreach (var channel in dropped)
            {
                // The first snapshot was empty, so every ConnectionSnapshot item is the reconnect's.
                var items = sink.Items(channel);
                var held = items.TakeWhile(item => item.MsgType != ConnectionSnapshot).Select(item => item.Offset).ToArray();
                var snapshot = items.Where(item => item.MsgType == ConnectionSnapshot).Select(item => item.Offset).ToArray();

                Assert.NotEmpty(held);
                if (channel == ChannelNames.Incident)
                {
                    // Every incident once: those held before the drop and those of the time away.
                    Assert.Equal(snapshot.Distinct().Count(), snapshot.Length);
                    Assert.Subset(snapshot.ToHashSet(), held.ToHashSet());
                }
                else
                {
                    // The latest State of the match. A message sent while the consumer was away raises
                    // its offset, so the snapshot is never under a lower offset than the last one held.
                    Assert.True(Assert.Single(snapshot) >= held[^1]);
                }
            }
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    [Fact]
    public async Task SampleConsumer_CutInTheIncidentSnapshotOfCase1037_Reconnects_AndIsServedTheWholeSnapshot()
    {
        const int batchSize = 5;
        var apiKey = Guid.NewGuid();
        var sink = new RecordingSink();
        await using var services = ConsumerServices(sink, apiKey, snapshotBatchSize: batchSize);
        var clients = ClientsOf(services);
        using var timeout = new CancellationTokenSource(Patience);
        string? runId = null;

        try
        {
            // The run is created first: it starts when the consumer connects, and the state of
            // the match is then served as the snapshot of each connection, in batches.
            using var created = await PostJson("/api/runs", $$"""{"caseId":1037,"apiKey":"{{apiKey}}"}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            using var caseFile = await GetJson("/api/cases/1037");
            var incidents = caseFile.RootElement.GetProperty("initialState").GetProperty("matches")[0]
                .GetProperty(ChannelNames.Incident).GetArrayLength();
            Assert.True(incidents > batchSize);

            await Task.WhenAll(clients.Select(client => client.ConnectAsync(timeout.Token)));

            // The incident hub ends one snapshot only: that of the connection made after the drop.
            await WaitUntilAsync(() => sink.EndedSnapshots(ChannelNames.Incident) >= 1, Patience);
            await DirectivesFiredAsync(runId, 1, Patience);

            using var run = await GetJson($"/api/runs/{runId}");
            var fired = Assert.Single(run.RootElement.GetProperty("summary").GetProperty("directives").EnumerateArray());
            Assert.Equal("connectionDrop", fired.GetProperty("directive").GetString());
            Assert.Equal(ChannelNames.Incident, Assert.Single(fired.GetProperty("channels").EnumerateArray()).GetString());

            // One batch on the connection the server closed, then the whole list on the next one.
            var snapshot = sink.Items(ChannelNames.Incident)
                .TakeWhile(item => item.MsgType == ConnectionSnapshot)
                .Select(item => item.Offset)
                .ToArray();
            var cut = snapshot.Take(batchSize).ToArray();
            var whole = snapshot.Skip(batchSize).ToArray();
            Assert.Equal(batchSize, sink.UpdateCounts(ChannelNames.Incident)[0]);
            Assert.True(whole.Length >= incidents, $"The snapshot after the drop held {whole.Length} of {incidents} incidents.");
            Assert.Equal(whole.Distinct().Count(), whole.Length);
            Assert.Subset(whole.ToHashSet(), cut.ToHashSet());

            // The other hubs were not closed: each ended the one snapshot of its connect.
            foreach (var channel in Channels.Where(channel => channel != ChannelNames.Incident))
            {
                await WaitUntilAsync(() => sink.EndedSnapshots(channel) >= 1, Patience);
                Assert.Equal(1, sink.EndedSnapshots(channel));
            }
        }
        finally
        {
            await EndAsync(clients, runId);
        }
    }

    /// <summary>Waits until the summary of a run lists a number of fired directives.</summary>
    /// <returns>The time, by the clock of the test, the summary was first seen to list them.</returns>
    private async Task<DateTimeOffset> DirectivesFiredAsync(string runId, int count, TimeSpan patience)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            using var run = await GetJson($"/api/runs/{runId}");
            if (run.RootElement.GetProperty("summary").TryGetProperty("directives", out var fired)
                && fired.ValueKind == JsonValueKind.Array
                && fired.GetArrayLength() >= count)
            {
                return DateTimeOffset.UtcNow;
            }

            Assert.True(watch.Elapsed < patience, $"The run did not fire {count} directive(s) within {patience}.");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private async Task EndAsync(IFeedClient[] clients, string? runId)
    {
        await Task.WhenAll(clients.Select(client => client.DisconnectAsync(CancellationToken.None)));
        if (runId is not null)
        {
            using var stop = await _sandbox.Client.PostAsync(new Uri($"/api/runs/{runId}/stop", UriKind.Relative), null);
        }
    }
}
