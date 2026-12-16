using System.Text;
using System.Text.Json;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.UnitTests.Hosting;
using Beter.Feed.TestingSandbox.Server.SignalR.Hubs;
using Beter.Feed.TestingSandbox.Common.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>
/// What the registry does with the output of its runs: a run whose directory cannot be made
/// fails before it plays, and a closed connection is named by who closed it.
/// </summary>
[Collection(SmallHosts.Name)]
public sealed class RunOutputWiringTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "run-wiring-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
    private readonly SilentSender _sender = new();
    private readonly OffsetSequence _offsets = new();
    private readonly RunGates _gates = new();
    private readonly RunFaults _faults;
    private readonly RunPlayer _player;
    private bool _hostStopping;

    public RunOutputWiringTests()
    {
        _faults = new RunFaults(_time, _ => Task.CompletedTask);
        _player = new RunPlayer(_time, _sender, _offsets, _gates, _faults, NullLogger.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
        else if (File.Exists(_directory))
        {
            File.Delete(_directory);
        }
    }

    [Fact]
    public void Create_OfARunWhoseDirectoryCannotBeMade_FailsTheRunAtOnce_WithTheFaultInItsError()
    {
        File.WriteAllText(_directory, "a file where the output directory would be");
        var registry = new RunRegistry(_time, _player, "3.0.0", runId => new RunOutput(Path.Combine(_directory, runId)));

        var run = registry.Create(Case(), Guid.NewGuid(), acceleration: 1, RunStart.Now, TimeSpan.FromSeconds(60));

        var manifest = run.ToManifest();
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.StartsWith(RunPlayer.OutputNotWrittenPrefix, manifest["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(manifest["finishedAt"]);
        Assert.Null(manifest["startedAt"]);
    }

    [Theory]
    [InlineData(false, false, "client")]
    [InlineData(true, false, "server")]
    [InlineData(false, true, "shutdown")]
    [InlineData(true, true, "server")]
    public async Task ConnectionClosed_IsWrittenToTheLiveRunsOfItsKey_ByWhoClosedIt(bool dropped, bool hostStopping, string by)
    {
        var registry = new RunRegistry(_time, _player, "3.0.0", runId => new RunOutput(Path.Combine(_directory, runId)), () => _hostStopping);
        var apiKey = Guid.NewGuid();
        var run = registry.Create(Case(), apiKey, acceleration: 1, RunStart.OnConnect, TimeSpan.FromSeconds(60));
        var other = registry.Create(Case(), Guid.NewGuid(), acceleration: 1, RunStart.OnConnect, TimeSpan.FromSeconds(60));
        var connection = new RunConnection("c1", apiKey, ChannelNames.Trading, "messagepack", 4) { Bound = true, Dropped = dropped };
        run.Output.Connected([connection], _time.GetUtcNow());
        _hostStopping = hostStopping;

        registry.ConnectionClosed(connection);

        var events = Events(run);
        Assert.Equal(new[] { "connected", "disconnected" }, events.Select(line => line.GetProperty("kind").GetString()));
        Assert.Equal("messagepack", events[0].GetProperty("protocol").GetString());
        Assert.Equal(4, events[0].GetProperty("snapshotBatchSize").GetInt32());
        Assert.Equal("c1", events[1].GetProperty("connectionId").GetString());
        Assert.Equal(by, events[1].GetProperty("by").GetString());
        Assert.Empty(Events(other));
        await registry.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void Create_NeverIssuesARunIdAnOutputDirectoryAlreadyHas()
    {
        var asked = new List<string>();
        var registry = new RunRegistry(
            _time,
            _player,
            "3.0.0",
            runId => new RunOutput(Path.Combine(_directory, runId)),
            outputTaken: runId =>
            {
                asked.Add(runId);
                return asked.Count <= 2;
            });

        var run = registry.Create(Case(), Guid.NewGuid(), acceleration: 1, RunStart.OnConnect, TimeSpan.FromSeconds(60));

        Assert.Equal(3, asked.Count);
        Assert.Equal(asked[2], run.RunId);
        Assert.Equal(new[] { run.RunId }, Directory.GetDirectories(_directory).Select(Path.GetFileName));
        run.TryStop(_time.GetUtcNow());
    }

    [Fact]
    public async Task ConnectionThatDoesNotTakeItsSnapshotInTime_IsClosedByTheServer()
    {
        var registry = new RunRegistry(_time, _player, "3.0.0", runId => new RunOutput(Path.Combine(_directory, runId)));
        var server = new SnapshotServer(_time, registry, _gates, _sender, _offsets, _faults);
        var filter = new RunBindingFilter(registry, server, _faults);
        var apiKey = Guid.NewGuid();
        var withState = """
            {
              "initialState": { "matches": [ { "trading": { "id": "m1", "sportId": 1, "timestamp": 1720000000000, "msgType": 1, "offset": 1 } } ] },
              "script": [
                { "at": 3600000, "channel": "trading", "messageType": "trading", "value": [
                  { "id": "m1", "sportId": 1, "timestamp": 1720003600000, "msgType": 1, "offset": 2 } ] } ]
            }
            """;
        var run = registry.Create(Case(withState), apiKey, acceleration: 1, RunStart.OnConnect, TimeSpan.FromSeconds(600));
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString($"?ApiKey={apiKey}");
        var caller = new Mock<HubCallerContext>();
        caller.Setup(context => context.Features.Get<IHttpContextFeature>().HttpContext).Returns(http);
        caller.Setup(context => context.ConnectionId).Returns("c1");
        caller.Setup(context => context.ConnectionAborted).Returns(CancellationToken.None);
        caller.Setup(context => context.Items).Returns(new Dictionary<object, object>());
        var context = new HubLifetimeContext(caller.Object, new Mock<IServiceProvider>().Object, new TradingHub());
        _sender.Stalls = true;

        var connect = filter.OnConnectedAsync(context, _ => Task.CompletedTask);
        await _sender.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _time.Advance(SnapshotServer.Patience);

        // The run plays on: its next entry is an hour of script time away.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        var events = Events(run);
        Assert.Equal(new[] { "runStarted", "connected", "disconnected" }, events.Select(line => line.GetProperty("kind").GetString()));
        Assert.Equal("server", events[2].GetProperty("by").GetString());
        await registry.StopAsync(CancellationToken.None);
    }

    private static CaseEntry Case(string file = """{ "script": [] }""") => new()
    {
        CaseId = 1,
        Summary = new CaseSummary("1.0.0", "baseline", null, [], "Output wiring test.", "Finished", [], 3),
        Content = Encoding.UTF8.GetBytes(file),
    };

    private JsonElement[] Events(Run run)
    {
        var path = Path.Combine(_directory, run.RunId, RunOutput.EventsFile);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();
    }

    private sealed class TradingHub : Hub, IHubIdentity
    {
        public HubKind Hub => HubKind.Trading;

        public HubVersion Version => HubVersion.Undefined;
    }

    /// <summary>A sender whose connection, when it stalls, takes nothing until the send is cancelled.</summary>
    private sealed class SilentSender : IPlaybackSender
    {
        public bool Stalls { get; set; }

        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(Guid apiKey, PlaybackMessage message, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task SendToConnectionAsync(string connectionId, PlaybackMessage message, CancellationToken cancellationToken)
        {
            if (Stalls)
            {
                Stalled.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }
    }
}
