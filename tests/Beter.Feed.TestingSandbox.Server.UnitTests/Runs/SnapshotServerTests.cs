using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.Cases;
using Beter.Feed.TestingSandbox.Server.Runs;
using Beter.Feed.TestingSandbox.Server.SignalR.Hubs;
using Beter.Feed.TestingSandbox.Common.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Beter.Feed.TestingSandbox.Server.UnitTests.Runs;

/// <summary>The serve of one connection's snapshot, and what the binding does when it fails.</summary>
public class SnapshotServerTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero));
    private readonly StallingSender _sender = new();
    private readonly RunGates _gates = new();
    private readonly RunFaults _faults;
    private readonly List<string> _dropped = [];
    private readonly RunRegistry _registry;
    private readonly SnapshotServer _server;

    public SnapshotServerTests()
    {
        var offsets = new OffsetSequence();
        _faults = new RunFaults(_time, connectionId =>
        {
            _dropped.Add(connectionId);
            return Task.CompletedTask;
        });
        _registry = new RunRegistry(_time, new RunPlayer(_time, _sender, offsets, _gates, _faults, NullLogger.Instance), "3.0.0");
        _server = new SnapshotServer(_time, _registry, _gates, _sender, offsets, _faults);
    }

    [Fact]
    public async Task Serve_OfAKeyWithoutRuns_SendsTheEmptyArrayToTheConnection_ThenJoinsIt()
    {
        var apiKey = Guid.NewGuid();
        var steps = new List<string>();
        _sender.Sent = message => steps.Add($"{message.Channel} {((Array)message.Payload).Length}");

        await _server.ServeAsync(apiKey, ChannelNames.Trading, "c1", 2, _ => Join(steps), CancellationToken.None);

        Assert.Equal(new[] { "trading 0", "join" }, steps);
        Assert.Equal(1, _gates.Of(apiKey).CurrentCount);
    }

    [Fact]
    public async Task Serve_ThatTheConnectionDoesNotTake_IsGivenUpAfterThePatience_AndLeavesTheGateFree()
    {
        var apiKey = Guid.NewGuid();
        var steps = new List<string>();
        _sender.Stalls = true;

        var serve = _server.ServeAsync(apiKey, ChannelNames.Trading, "c1", 0, _ => Join(steps), CancellationToken.None);
        _time.Advance(SnapshotServer.Patience - TimeSpan.FromSeconds(1));
        Assert.False(serve.IsCompleted);

        // The gate of the key is held meanwhile: no run of the key sends an entry.
        Assert.Equal(0, _gates.Of(apiKey).CurrentCount);
        _time.Advance(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serve);
        Assert.Empty(steps);
        Assert.Equal(1, _gates.Of(apiKey).CurrentCount);
    }

    [Fact]
    public async Task Serve_OfAConnectionThatCloses_EndsAndLeavesTheGateFree()
    {
        var apiKey = Guid.NewGuid();
        using var aborted = new CancellationTokenSource();
        _sender.Stalls = true;

        var serve = _server.ServeAsync(apiKey, ChannelNames.Trading, "c1", 0, _ => Task.CompletedTask, aborted.Token);
        await aborted.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serve);
        Assert.Equal(1, _gates.Of(apiKey).CurrentCount);
    }

    [Fact]
    public async Task Binding_CountsTheConnectionOnceItHasItsSnapshot_AndOffWhenItCloses()
    {
        var apiKey = Guid.NewGuid();
        var steps = new List<string>();
        var hub = new TradingHub(steps);
        var groups = new Mock<IGroupManager>();
        groups.Setup(manager => manager.AddToGroupAsync("c1", RunGroups.Of(apiKey), It.IsAny<CancellationToken>())).Returns(() => Join(steps));
        hub.Groups = groups.Object;
        _sender.Sent = message => steps.Add($"{message.Channel} {((Array)message.Payload).Length}");
        var filter = new RunBindingFilter(_registry, _server, _faults);
        var context = Context(apiKey, hub, CancellationToken.None);

        await filter.OnConnectedAsync(context, _ => Join(steps, "hub"));

        Assert.Equal(new[] { "hub", "trading 0", "join" }, steps);
        Assert.Equal(1, _registry.ConnectedKeys);

        await filter.OnDisconnectedAsync(context, null, (_, _) => Task.CompletedTask);

        Assert.Equal(0, _registry.ConnectedKeys);
    }

    [Fact]
    public async Task Binding_OfAConnectThatFails_TakesTheConnectionOffTheHub_AndDoesNotCountIt()
    {
        var apiKey = Guid.NewGuid();
        var steps = new List<string>();
        var hub = new TradingHub(steps);
        var filter = new RunBindingFilter(_registry, _server, _faults);
        var context = Context(apiKey, hub, new CancellationToken(canceled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filter.OnConnectedAsync(context, _ => Join(steps, "hub")));

        Assert.Equal(new[] { "hub", "disconnected" }, steps);
        Assert.Equal(0, _registry.ConnectedKeys);
        await filter.OnDisconnectedAsync(context, null, (_, _) => Task.CompletedTask);
        Assert.Equal(0, _registry.ConnectedKeys);
    }

    [Fact]
    public async Task Serve_OfAConnectionADirectiveClosedWhileItWaitedForTheGate_SendsItNothing_AndDoesNotBindIt()
    {
        var apiKey = Guid.NewGuid();
        var steps = new List<string>();
        _sender.Sent = message => steps.Add($"{message.Channel} {((Array)message.Payload).Length}");
        _faults.Opened("c1", apiKey, ChannelNames.Trading);
        _faults.Find("c1")!.Dropped = true;

        Assert.False(await _server.ServeAsync(apiKey, ChannelNames.Trading, "c1", 0, _ => Join(steps), CancellationToken.None));

        Assert.Empty(steps);
        Assert.Empty(_faults.BoundOf(apiKey));
        Assert.Equal(1, _gates.Of(apiKey).CurrentCount);
    }

    [Fact]
    public async Task Serve_FiresADirectiveThatWaitsForABatch_Once_OnTheFirstConnectionOfItsChannelThatIsSentIt()
    {
        var apiKey = Guid.NewGuid();
        var run = _registry.Create(
            Case("""
                {
                  "initialState": { "matches": [
                    { "trading": { "id": "m1", "sportId": 1, "timestamp": 1720000000000, "msgType": 1, "offset": 1 } },
                    { "trading": { "id": "m2", "sportId": 2, "timestamp": 1720000000000, "msgType": 1, "offset": 2 } },
                    { "trading": { "id": "m3", "sportId": 3, "timestamp": 1720000000000, "msgType": 1, "offset": 3 } } ] },
                  "script": [
                    { "after": { "event": "snapshotServed", "batch": 1 }, "directive": "heartbeatStop", "channels": ["trading"] },
                    { "after": { "event": "snapshotServed", "batch": 2 }, "directive": "connectionDrop", "channels": ["trading", "incident"] },
                    { "at": 60000, "channel": "trading", "messageType": "trading", "value": [] } ] }
                """),
            apiKey,
            acceleration: 1,
            RunStart.OnConnect,
            TimeSpan.FromSeconds(60));
        var steps = new List<string>();
        _sender.Sent = message => steps.Add($"{message.Channel} {((Array)message.Payload).Length}");
        foreach (var connectionId in new[] { "wide", "c1", "c2" })
        {
            _faults.Opened(connectionId, apiKey, ChannelNames.Trading);
        }

        // One batch only: the heartbeat stop fires, the drop keeps waiting.
        Assert.True(await _server.ServeAsync(apiKey, ChannelNames.Trading, "wide", 0, _ => Join(steps), CancellationToken.None));
        Assert.Equal(3, _faults.SilentConnections(HubKind.Trading).Count);
        Assert.Empty(_dropped);

        // The second batch of the next connection: it is dropped, receives no more and is not bound.
        steps.Clear();
        Assert.False(await _server.ServeAsync(apiKey, ChannelNames.Trading, "c1", 1, _ => Join(steps), CancellationToken.None));
        Assert.Equal(new[] { "trading 1", "trading 1" }, steps);
        Assert.Equal(new[] { "c1" }, _dropped);
        Assert.Equal(1, _gates.Of(apiKey).CurrentCount);

        // Both fired once: the next connection takes its snapshot whole.
        steps.Clear();
        Assert.True(await _server.ServeAsync(apiKey, ChannelNames.Trading, "c2", 1, _ => Join(steps), CancellationToken.None));
        Assert.Equal(new[] { "trading 1", "trading 1", "trading 1", "trading 0", "join" }, steps);
        Assert.Equal(new[] { "c1" }, _dropped);
        Assert.Equal(
            new[] { "0 heartbeatStop", "1 connectionDrop" },
            run.ToManifest()["summary"]!["directives"]!.AsArray().Select(fired => $"{fired!["scriptIndex"]} {fired["directive"]}"));
        await _registry.StopAsync(CancellationToken.None);
    }

    private static CaseEntry Case(string file) => new()
    {
        CaseId = 1,
        Summary = new CaseSummary("1.0.0", "transport-faults", null, [], "Snapshot test.", "Finished", [], 3),
        Content = System.Text.Encoding.UTF8.GetBytes(file),
    };

    private static Task Join(List<string> steps, string step = "join")
    {
        steps.Add(step);
        return Task.CompletedTask;
    }

    private static HubLifetimeContext Context(Guid apiKey, Hub hub, CancellationToken aborted)
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString($"?ApiKey={apiKey}&snapshotBatchSize=2");
        var caller = new Mock<HubCallerContext>();
        caller.Setup(context => context.Features.Get<IHttpContextFeature>().HttpContext).Returns(http);
        caller.Setup(context => context.ConnectionId).Returns("c1");
        caller.Setup(context => context.ConnectionAborted).Returns(aborted);
        caller.Setup(context => context.Items).Returns(new Dictionary<object, object>());
        return new HubLifetimeContext(caller.Object, new Mock<IServiceProvider>().Object, hub);
    }

    private sealed class TradingHub : Hub, IHubIdentity
    {
        private readonly List<string> _steps;

        public TradingHub(List<string> steps)
        {
            _steps = steps;
        }

        public HubKind Hub => HubKind.Trading;

        public HubVersion Version => HubVersion.Undefined;

        public override Task OnDisconnectedAsync(Exception exception)
        {
            _steps.Add("disconnected");
            return Task.CompletedTask;
        }
    }

    /// <summary>A sender whose connection, when it stalls, takes nothing until the send is cancelled.</summary>
    private sealed class StallingSender : IPlaybackSender
    {
        public bool Stalls { get; set; }

        public Action<PlaybackMessage> Sent { get; set; } = _ => { };

        public Task SendAsync(Guid apiKey, PlaybackMessage message, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task SendToConnectionAsync(string connectionId, PlaybackMessage message, CancellationToken cancellationToken)
        {
            if (Stalls)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            Sent(message);
        }
    }
}
