#nullable enable

using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.SignalR;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The lifetime manager of a hub, as SignalR ships it, that also makes every connection of
/// the hub known to <see cref="HubConnections"/> for as long as it is open.
/// </summary>
/// <typeparam name="THub">The hub.</typeparam>
internal sealed class RunHubLifetimeManager<THub> : DefaultHubLifetimeManager<THub>
    where THub : Hub
{
    private readonly HubConnections _connections;

    /// <summary>Initializes a new instance of the <see cref="RunHubLifetimeManager{THub}"/> class.</summary>
    /// <param name="logger">The logger of the manager.</param>
    /// <param name="connections">The open connections.</param>
    [SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The base class takes the logger of its own type.")]
    public RunHubLifetimeManager(ILogger<DefaultHubLifetimeManager<THub>> logger, HubConnections connections)
        : base(logger)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    /// <inheritdoc />
    public override Task OnConnectedAsync(HubConnectionContext connection)
    {
        _connections.Add(connection);
        return base.OnConnectedAsync(connection);
    }

    /// <inheritdoc />
    public override Task OnDisconnectedAsync(HubConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connections.Remove(connection.ConnectionId);
        return base.OnDisconnectedAsync(connection);
    }
}
