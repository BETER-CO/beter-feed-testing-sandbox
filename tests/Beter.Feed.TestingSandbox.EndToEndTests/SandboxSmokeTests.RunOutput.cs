using System.Net;
using System.Text;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Consumer.Options;
using Beter.Feed.TestingSandbox.Models.TradingInfos;
using LateApexEarlySpeed.Json.Schema;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// The run output through the container: the smoke cases played to the sample consumer, and
/// what each run leaves on the directory mounted at <c>/output</c> and over the run operations.
/// </summary>
public partial class SandboxSmokeTests
{
    /// <summary>The smoke cases of the image and the hub protocol each is played over.</summary>
    private static readonly (int caseId, string protocol)[] SmokeCases =
    [
        (1001, FeedServiceOptions.JsonProtocol),
        (1002, FeedServiceOptions.JsonProtocol),
        (1022, FeedServiceOptions.JsonProtocol),
        (2001, FeedServiceOptions.JsonProtocol),
        (2002, FeedServiceOptions.MessagePackProtocol),
        (3001, FeedServiceOptions.JsonProtocol),
    ];

    // The longest smoke case, 1001, spans 701 s of feed time: about 35 s at acceleration 20.
    private static readonly TimeSpan OutputPatience = TimeSpan.FromMinutes(6);

    private static readonly JsonValidator RunManifest = SchemaOf("run");
    private static readonly JsonValidator MessageLine = SchemaOf("message");
    private static readonly JsonValidator EventLine = SchemaOf("event");

    [Fact]
    public async Task SampleConsumer_PlaysTheSmokeCases_AndEveryRunLeavesItsOutputOnTheMount_TheSameOverTheOperations()
    {
        using var smoke = await GetJson("/api/cases?tag=smoke");

        // Every smoke case of the image is played, each under a key of its own, side by side.
        Assert.Equal(
            SmokeCases.Select(played => played.caseId).Order(),
            smoke.RootElement.EnumerateArray().Select(row => row.GetProperty("caseId").GetInt32()).Order());
        await Task.WhenAll(SmokeCases.Select(played => PlayAndReadOutputAsync(played.caseId, played.protocol)));
    }

    private static JsonValidator SchemaOf(string name) => new(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "contract", "schemas", "run-output", "v1", name + ".schema.json")));

    private static string? Failure(JsonValidator validator, JsonElement instance)
    {
        var result = validator.Validate(instance);
        return result.IsValid
            ? null
            : string.Join("; ", result.ValidationErrors.Select(error => $"{error.Keyword} at '{error.InstanceLocation}': {error.ErrorMessage}"));
    }

    private static JsonElement[] Lines(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        Assert.True(text.Length == 0 || text.EndsWith('\n'), "The stream ends inside a line.");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }

    /// <summary>The status of a market as the run summary counts it, from the outcomes the consumer received.</summary>
    private static string StatusOf(MarketModel market)
    {
        var statuses = (market.Outcomes ?? []).Select(outcome => outcome.Status ?? 0).ToHashSet();
        if (statuses.Contains(1))
        {
            return "Opened";
        }

        if (statuses.Contains(3))
        {
            return "Resulted";
        }

        return statuses.Contains(2) ? "Removed" : "Undefined";
    }

    private async Task PlayAndReadOutputAsync(int caseId, string protocol)
    {
        var expected = await ItemCountsOfCaseAsync(caseId);
        var apiKey = Guid.NewGuid();
        var sink = new RecordingSink();
        await using var services = ConsumerServices(sink, apiKey, protocol: protocol);
        var clients = ClientsOf(services);
        using var timeout = new CancellationTokenSource(Patience);
        string runId;

        try
        {
            await Task.WhenAll(clients.Select(client => client.ConnectAsync(timeout.Token)));
            foreach (var channel in Channels)
            {
                await sink.First(channel, HubMethods.OnUpdate, Patience);
            }

            using var created = await PostJson("/api/runs", $$"""{"caseId":{{caseId}},"apiKey":"{{apiKey}}","acceleration":20}""");
            runId = created.RootElement.GetProperty("runId").GetString()!;
            await WaitForCompletedAsync(runId, OutputPatience);
            foreach (var channel in Channels)
            {
                await WaitUntilAsync(() => sink.UpdateCounts(channel).Count >= expected[channel].Length, Patience);
            }
        }
        finally
        {
            await Task.WhenAll(clients.Select(client => client.DisconnectAsync(CancellationToken.None)));
        }

        // The three files on the mount are the bytes of the three operations.
        var directory = Path.Combine(_sandbox.OutputDirectory, "runs", runId);
        var manifestBytes = await File.ReadAllBytesAsync(Path.Combine(directory, "run.json"));
        var messageBytes = await File.ReadAllBytesAsync(Path.Combine(directory, "messages.jsonl"));
        var eventBytes = await File.ReadAllBytesAsync(Path.Combine(directory, "events.jsonl"));
        Assert.Equal(manifestBytes, await GetBytes($"/api/runs/{runId}"));
        Assert.Equal(messageBytes, await GetBytes($"/api/runs/{runId}/messages"));
        Assert.Equal(eventBytes, await GetBytes($"/api/runs/{runId}/events"));

        using var manifest = JsonDocument.Parse(manifestBytes);
        var messages = Lines(messageBytes);
        var events = Lines(eventBytes);
        Assert.Null(Failure(RunManifest, manifest.RootElement));
        Assert.All(messages, line => Assert.Null(Failure(MessageLine, line)));
        Assert.All(events, line => Assert.Null(Failure(EventLine, line)));
        Assert.Equal("completed", manifest.RootElement.GetProperty("status").GetString());
        Assert.Equal(caseId, manifest.RootElement.GetProperty("case").GetProperty("caseId").GetInt32());
        var summary = manifest.RootElement.GetProperty("summary");

        // The transcript holds every item the consumer received, in the JSON form whatever the hub protocol.
        Assert.Equal(Enumerable.Range(1, messages.Length).Select(seq => (long)seq), messages.Select(line => line.GetProperty("seq").GetInt64()));
        Assert.Equal(4, messages.Select(line => line.GetProperty("connectionId").GetString()).Distinct().Count());
        var match = Assert.Single(summary.GetProperty("matches").EnumerateArray());
        var matchId = match.GetProperty("matchId").GetString()!;
        Assert.All(messages, line =>
        {
            Assert.Equal(matchId, line.GetProperty("matchId").GetString());
            Assert.Equal(matchId, line.GetProperty("payload").GetProperty("id").GetString());
            Assert.Equal(line.GetProperty("offset").GetInt64(), line.GetProperty("payload").GetProperty("offset").GetInt64());
            Assert.Equal(line.GetProperty("msgType").GetInt32(), line.GetProperty("payload").GetProperty("msgType").GetInt32());
        });
        foreach (var channel in Channels)
        {
            Assert.Equal(expected[channel], sink.UpdateCounts(channel));
            Assert.Equal(expected[channel].Sum(), messages.Count(line => line.GetProperty("channel").GetString() == channel));
            Assert.Equal(expected[channel].Sum(), summary.GetProperty("messages").GetProperty(channel).GetProperty("sent").GetInt32());
        }

        // The timeline: the run, and the four connections of the consumer under the protocol they speak.
        Assert.Equal(Enumerable.Range(1, events.Length).Select(seq => (long)seq), events.Select(line => line.GetProperty("seq").GetInt64()));
        Assert.Equal("runStarted", events[0].GetProperty("kind").GetString());
        Assert.Equal("runCompleted", events[^1].GetProperty("kind").GetString());
        var connected = events.Where(line => line.GetProperty("kind").GetString() == "connected").ToArray();
        Assert.Equal(Channels.Order(), connected.Select(line => line.GetProperty("channel").GetString()).Order());
        Assert.All(connected, line => Assert.Equal(protocol, line.GetProperty("protocol").GetString()));
        Assert.Equal(
            connected.Select(line => line.GetProperty("connectionId").GetString()).Order(),
            messages.Select(line => line.GetProperty("connectionId").GetString()).Distinct().Order());
        Assert.Equal(4, summary.GetProperty("connections").GetInt32());

        // The markets of the summary are the markets of the last trading message the consumer holds.
        var last = Assert.Single(sink.LastTrading);
        Assert.Equal(matchId, last.Key);
        var counted = new Dictionary<string, int>(StringComparer.Ordinal) { ["Opened"] = 0, ["Removed"] = 0, ["Resulted"] = 0 };
        foreach (var market in last.Value.Markets ?? [])
        {
            counted[StatusOf(market)] = counted.GetValueOrDefault(StatusOf(market)) + 1;
        }

        Assert.Equal(
            counted.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            match.GetProperty("marketsByStatus").EnumerateObject()
                .ToDictionary(field => field.Name, field => field.Value.GetInt32())
                .OrderBy(pair => pair.Key, StringComparer.Ordinal));

        // Removing the run removes its directory from the mount.
        using var deleted = await _sandbox.Client.DeleteAsync(new Uri($"/api/runs/{runId}", UriKind.Relative));
        using var gone = await _sandbox.Client.GetAsync(new Uri($"/api/runs/{runId}/messages", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.False(Directory.Exists(directory), $"{directory} is left after DELETE /api/runs/{runId}.");
    }

    private async Task<byte[]> GetBytes(string path)
    {
        using var response = await _sandbox.Client.GetAsync(new Uri(path, UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync();
    }
}
