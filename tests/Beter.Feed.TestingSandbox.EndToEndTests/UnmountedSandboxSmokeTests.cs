using System.Net;
using System.Text;
using System.Text.Json;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// The end-to-end test through a container that has no mount at <c>/output</c>: the user of
/// the image writes the output of a run to the directory the image carries.
/// </summary>
[Trait("Category", "smoke")]
public class UnmountedSandboxSmokeTests : IClassFixture<UnmountedSandboxContainer>
{
    private readonly UnmountedSandboxContainer _sandbox;

    public UnmountedSandboxSmokeTests(UnmountedSandboxContainer sandbox)
    {
        _sandbox = sandbox;
    }

    [Fact]
    public async Task Run_WithoutAMountAtOutput_LeavesItsOutputOverTheOperations()
    {
        using var smoke = JsonDocument.Parse(await _sandbox.Client.GetStringAsync(new Uri("/api/cases?tag=smoke", UriKind.Relative)));
        var caseId = smoke.RootElement[0].GetProperty("caseId").GetInt32();
        using var request = new StringContent(
            $$"""{"caseId":{{caseId}},"apiKey":"{{Guid.NewGuid()}}","start":"now","acceleration":20}""",
            Encoding.UTF8,
            "application/json");

        using var started = await _sandbox.Client.PostAsync(new Uri("/api/runs", UriKind.Relative), request);
        var startedText = await started.Content.ReadAsStringAsync();
        Assert.True(started.StatusCode == HttpStatusCode.Created, $"POST /api/runs answered {(int)started.StatusCode}: {startedText}");
        using var created = JsonDocument.Parse(startedText);
        var runId = created.RootElement.GetProperty("runId").GetString();

        using var stopped = await _sandbox.Client.PostAsync(new Uri($"/api/runs/{runId}/stop", UriKind.Relative), content: null);
        var stoppedText = await stopped.Content.ReadAsStringAsync();
        Assert.True(stopped.StatusCode == HttpStatusCode.OK, $"POST /api/runs/{runId}/stop answered {(int)stopped.StatusCode}: {stoppedText}");

        using var manifest = JsonDocument.Parse(await _sandbox.Client.GetStringAsync(new Uri($"/api/runs/{runId}", UriKind.Relative)));
        using var messages = await _sandbox.Client.GetAsync(new Uri($"/api/runs/{runId}/messages", UriKind.Relative));
        var events = await _sandbox.Client.GetStringAsync(new Uri($"/api/runs/{runId}/events", UriKind.Relative));

        Assert.Equal("stopped", manifest.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, manifest.RootElement.GetProperty("error").ValueKind);
        Assert.Equal(HttpStatusCode.OK, messages.StatusCode);
        Assert.NotEmpty(events);
    }
}
