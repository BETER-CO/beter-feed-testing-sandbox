#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The open connections of the four hubs, kept so that a <c>connectionDrop</c> directive can
/// close one from the server side.
/// </summary>
internal sealed class HubConnections
{
    /// <summary>How long a connection may take to receive the close message before it is closed regardless.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, HubConnectionContext> _connections = new(StringComparer.Ordinal);

    /// <summary>A connection is open.</summary>
    /// <param name="connection">The connection.</param>
    public void Add(HubConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        _connections[connection.ConnectionId] = connection;
    }

    /// <summary>The hub protocol of an open connection.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <returns><c>json</c> or <c>messagepack</c>; <c>json</c> for a connection that is not open.</returns>
    public string ProtocolOf(string connectionId) =>
        _connections.TryGetValue(connectionId, out var connection) ? connection.Protocol.Name : "json";

    /// <summary>A connection is closed.</summary>
    /// <param name="connectionId">The connection.</param>
    public void Remove(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>
    /// Closes a connection from the server side. The client first receives the SignalR close
    /// message that allows a reconnect, the one a feed host sends when it shuts down; a close
    /// without it tells a SignalR client not to reconnect. An unknown connection is passed over.
    /// </summary>
    /// <param name="connectionId">The connection.</param>
    /// <returns>The close.</returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A connection that cannot be sent the close message is closed regardless.")]
    public async Task DropAsync(string connectionId)
    {
        if (!_connections.TryGetValue(connectionId, out var connection))
        {
            return;
        }

        try
        {
            using var patience = new CancellationTokenSource(Patience);
            await connection.WriteAsync(new CloseMessage(error: null, allowReconnect: true), patience.Token);
        }
        catch (Exception)
        {
            // The connection does not read or is gone already.
        }

        connection.Abort();
    }
}
