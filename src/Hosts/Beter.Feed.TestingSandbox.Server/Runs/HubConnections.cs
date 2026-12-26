#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// The open connections of the four hubs, kept so that a <c>connectionDrop</c> directive can
/// close one from the server side.
/// </summary>
internal sealed class HubConnections
{
    /// <summary>How long a long-polling connection may take to receive the close message before it is closed regardless.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a drop waits before it aborts the HTTP connection. An abort discards what the
    /// host has written and not yet sent, so the wait lets the last message before the drop arrive.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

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
    /// Closes a connection from the server side as a feed host closes one when it shuts down:
    /// it aborts the HTTP connection and sends no SignalR close message, so the client sees its
    /// connection end with an error. A long-polling connection has no HTTP connection of its
    /// own to abort: the client receives the SignalR close message that allows a reconnect and
    /// the connection ends with no error. An unknown connection is passed over.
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

        var transport = connection.Features.Get<IHttpTransportFeature>()?.TransportType;
        if (transport is HttpTransportType.WebSockets or HttpTransportType.ServerSentEvents && connection.GetHttpContext() is { } http)
        {
            await Task.Delay(Settle);
            if (!_connections.ContainsKey(connectionId))
            {
                // The client left while the drop waited.
                return;
            }

            try
            {
                // The dispatch of the hub ends with the transport; the close message it then writes reaches no one.
                http.Abort();
            }
            catch (ObjectDisposedException)
            {
                // The request ended between the look and the abort.
            }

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

        // An abort alone ends in a close message that forbids the reconnect.
        connection.Abort();
    }
}
