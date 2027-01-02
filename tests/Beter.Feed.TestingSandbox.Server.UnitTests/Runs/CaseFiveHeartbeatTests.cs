using System.Diagnostics;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// Case <c>5</c> of the image's case set: the heartbeat of the four hubs stops at 60 000 ms
/// of the script clock and resumes at 120 000 ms. The case accepts an acceleration of 3 at
/// most, so the silence lasts 20 s of real time at least, three missed heartbeats or more.
/// </summary>
[Collection(ImageCaseSet.Name)]
public class CaseFiveHeartbeatTests
{
    private const long StopAt = 60_000;
    private const long ResumeAt = 120_000;

    /// <summary>
    /// Three missed heartbeats of the image, whose hubs beat every 5 s of real time whatever the
    /// acceleration. The host of these tests beats every second.
    /// </summary>
    private const long ThreeMissedHeartbeats = 15_000;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly ImageCaseSetHost _host;

    public CaseFiveHeartbeatTests(ImageCaseSetHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task CaseFive_AtItsHighestAcceleration_ItsFourHubsSilentFromTheStopToTheResume_ForThreeMissedHeartbeats()
    {
        using var served = await _host.Client.GetAsync("/api/cases/5");
        using var caseFile = JsonDocument.Parse(await served.Content.ReadAsStreamAsync());
        var acceleration = caseFile.RootElement.GetProperty("maxAcceleration").GetDouble();

        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId = 5, apiKey = apiKey.ToString(), acceleration });
        var runId = run.GetProperty("runId").GetString();

        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        await using var other = await FeedConsumer.ConnectAsync(_host, Guid.NewGuid());
        var manifest = await DirectivesFiredAsync(runId, 2);
        var (stop, resume) = (FaultDirectiveTests.FiredAt(manifest, 0), FaultDirectiveTests.FiredAt(manifest, 1));
        foreach (var channel in FeedConsumer.Channels)
        {
            await FaultDirectiveTests.WaitForHeartbeatAfterAsync(consumer, channel, resume);
        }

        // The match plays on for 461 s of the script clock; the silence is over, so the run is stopped.
        await RunsClient.StopAsync(_host, runId);
        await RunsClient.WaitForStatusAsync(_host, runId, "stopped", Patience);

        var fired = manifest.GetProperty("summary").GetProperty("directives").EnumerateArray().ToArray();
        Assert.Equal(new[] { "heartbeatStop", "heartbeatResume" }, fired.Select(directive => directive.GetProperty("directive").GetString()));
        Assert.All(fired, directive => Assert.Equal(FeedConsumer.Channels, directive.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString())));
        var startedAt = RunsClient.Instant(manifest, "startedAt").ToUnixTimeMilliseconds();
        Assert.InRange(stop - startedAt, (StopAt / acceleration) - 2, (StopAt / acceleration) + 1500);
        Assert.InRange(resume - startedAt, (ResumeAt / acceleration) - 2, (ResumeAt / acceleration) + 1500);

        // At the highest acceleration the case accepts the silence is the shortest it can be.
        Assert.True(resume - stop >= ThreeMissedHeartbeats, $"The silence lasted {resume - stop} ms at acceleration {acceleration}.");
        Assert.All(
            FeedConsumer.Channels,
            channel => Assert.DoesNotContain(consumer.Heartbeats(channel), sentAt => sentAt > stop + FaultDirectiveTests.Slack && sentAt < resume));
        Assert.All(FeedConsumer.Channels, channel => Assert.Contains(consumer.Heartbeats(channel), sentAt => sentAt < stop));

        // Another key beats on trading throughout, once a second on this host.
        Assert.True(FaultDirectiveTests.Between(other.Heartbeats("trading"), stop, resume) >= 10);
    }

    /// <summary>Polls a run until its summary lists a number of fired directives.</summary>
    private async Task<JsonElement> DirectivesFiredAsync(string runId, int count)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var manifest = await RunsClient.GetAsync(_host, runId);
            if (manifest.GetProperty("summary").GetProperty("directives").GetArrayLength() >= count)
            {
                return manifest;
            }

            Assert.True(watch.Elapsed < Patience, $"Run {runId} did not fire {count} directive(s) within {Patience}: {manifest}");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
    }
}
