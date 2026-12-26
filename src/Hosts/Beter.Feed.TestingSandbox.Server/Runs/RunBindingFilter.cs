#nullable enable

using Beter.Feed.TestingSandbox.Server.SignalR.Helpers;
using Beter.Feed.TestingSandbox.Server.SignalR.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// Binds every hub connection to the runs of its feed <c>ApiKey</c>: once the hub has accepted
/// the connection, it receives its snapshot, the state of the key's playing runs on its
/// channel, and joins the group of its key in the same step, so a client that has the
/// snapshot receives every later message of the key and none twice; then the registry counts
/// it. A connection that closes before it has its snapshot, or does not take it in time, is
/// taken off the hub and closed. A closed connection is counted off and written to the
/// timeline of the runs that name it. Every connection is made known to
/// <see cref="RunFaults"/>, through which a <c>connectionDrop</c> directive closes it.
/// </summary>
internal sealed class RunBindingFilter : IHubFilter
{
    private static readonly object KeyItem = new();

    private readonly RunRegistry _registry;
    private readonly SnapshotServer _snapshots;
    private readonly RunFaults _faults;
    private readonly Func<string, string> _protocolOf;

    /// <summary>Initializes a new instance of the <see cref="RunBindingFilter"/> class.</summary>
    /// <param name="registry">The runs.</param>
    /// <param name="snapshots">Serves the snapshot of a connection.</param>
    /// <param name="faults">Knows the connections a directive acts on.</param>
    /// <param name="protocolOf">Names the hub protocol of a connection, by its id; null for <c>json</c>.</param>
    public RunBindingFilter(RunRegistry registry, SnapshotServer snapshots, RunFaults faults, Func<string, string>? protocolOf = null)
    {
        _protocolOf = protocolOf ?? (static _ => "json");
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _faults = faults ?? throw new ArgumentNullException(nameof(faults));
    }

    /// <inheritdoc />
    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var apiKey = context.Context.GetKey();
        if (apiKey == Guid.Empty || ChannelOf(context.Hub) is not { } channel)
        {
            await next(context);
            return;
        }

        // Known before the hub adds the connection to its heartbeat group, so a connection of
        // a key under a heartbeat stop receives no heartbeat from its first moment.
        var connectionId = context.Context.ConnectionId;
        if (!_faults.Opened(connectionId, apiKey, channel, _protocolOf(connectionId), context.Context.GetSnapshotBatchSize()))
        {
            // A connectionHold fired after this connect was let through: the connection is
            // closed as the hold closed the others, and it leaves no line.
            context.Context.Abort();
            return;
        }

        try
        {
            await next(context);
        }
        catch
        {
            Closed(connectionId);
            throw;
        }

        bool bound;
        try
        {
            bound = await _snapshots.ServeAsync(
                apiKey,
                channel,
                connectionId,
                context.Context.GetSnapshotBatchSize(),
                async token =>
                {
                    await context.Hub.Groups.AddToGroupAsync(connectionId, RunGroups.Of(apiKey), token);
                    _faults.Bound(connectionId);
                },
                context.Context.ConnectionAborted);
        }
        catch (Exception defect)
        {
            // SignalR closes a connection whose connect failed without the hub's disconnect.
            // A serve cancelled while the client is still there is the sandbox giving up on it.
            Closed(connectionId, defect is OperationCanceledException && !context.Context.ConnectionAborted.IsCancellationRequested);
            await context.Hub.OnDisconnectedAsync(defect);
            throw;
        }

        if (!bound)
        {
            // A directive closed the connection during its snapshot, or before it. The connect
            // does not fail here: SignalR tells a client whose connect failed not to reconnect.
            return;
        }

        context.Context.Items[KeyItem] = apiKey;
        _registry.ConnectionJoined(apiKey);
    }

    /// <inheritdoc />
    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        Closed(context.Context.ConnectionId);
        if (context.Context.Items.Remove(KeyItem, out var apiKey) && apiKey is Guid key)
        {
            _registry.ConnectionLeft(key);
        }

        return next(context, exception);
    }

    private static string? ChannelOf(Hub hub) => hub is IHubIdentity identity ? RunChannels.Of(identity.Hub) : null;

    private void Closed(string connectionId, bool byTheSandbox = false)
    {
        if (_faults.Closed(connectionId) is { } connection)
        {
            connection.Dropped |= byTheSandbox;
            _registry.ConnectionClosed(connection);
        }
    }
}
