using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// Case <c>5</c> of the image's case set: the heartbeat of the four hubs stops at 60 000 ms
/// of the script clock and resumes at 75 000 ms, three missed heartbeats later, and the
/// match plays on to its finish at 581 s.
/// </summary>
[Collection(ImageCaseSet.Name)]
public class CaseFiveHeartbeatTests
{
    private const double Acceleration = 10;
    private const long StopAt = 60_000;
    private const long ResumeAt = 75_000;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly ImageCaseSetHost _host;

    public CaseFiveHeartbeatTests(ImageCaseSetHost host)
    {
        _host = host;
    }

    [Fact]
    public async Task CaseFive_PlaysToCompleted_ItsFourHubsSilentFromTheStopToTheResume_OnTheScriptClock()
    {
        var apiKey = Guid.NewGuid();
        var run = await RunsClient.StartAsync(_host, new { caseId = 5, apiKey = apiKey.ToString(), acceleration = Acceleration });
        var runId = run.GetProperty("runId").GetString();

        await using var consumer = await FeedConsumer.ConnectAsync(_host, apiKey);
        await using var other = await FeedConsumer.ConnectAsync(_host, Guid.NewGuid());
        var manifest = await RunsClient.WaitForStatusAsync(_host, runId, "completed", Patience);
        var (stop, resume) = (FaultDirectiveTests.FiredAt(manifest, 0), FaultDirectiveTests.FiredAt(manifest, 1));
        foreach (var channel in FeedConsumer.Channels)
        {
            await FaultDirectiveTests.WaitForHeartbeatAfterAsync(consumer, channel, resume);
        }

        var fired = manifest.GetProperty("summary").GetProperty("directives").EnumerateArray().ToArray();
        Assert.Equal(new[] { "heartbeatStop", "heartbeatResume" }, fired.Select(directive => directive.GetProperty("directive").GetString()));
        Assert.All(fired, directive => Assert.Equal(FeedConsumer.Channels, directive.GetProperty("channels").EnumerateArray().Select(channel => channel.GetString())));
        var startedAt = RunsClient.Instant(manifest, "startedAt").ToUnixTimeMilliseconds();
        Assert.InRange(stop - startedAt, (StopAt / Acceleration) - 2, (StopAt / Acceleration) + 1500);
        Assert.InRange(resume - startedAt, (ResumeAt / Acceleration) - 2, (ResumeAt / Acceleration) + 1500);

        Assert.All(
            FeedConsumer.Channels,
            channel => Assert.DoesNotContain(consumer.Heartbeats(channel), sentAt => sentAt > stop + FaultDirectiveTests.Slack && sentAt < resume));
        Assert.All(FeedConsumer.Channels, channel => Assert.Contains(consumer.Heartbeats(channel), sentAt => sentAt < stop));
        Assert.True(FaultDirectiveTests.Between(other.Heartbeats("trading"), stop, resume) >= 1);
    }
}
