#nullable enable

using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Common.Enums;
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
/// taken off the hub and closed. A closed connection is counted off; no run closes one.
/// </summary>
internal sealed class RunBindingFilter : IHubFilter
{
    private static readonly object KeyItem = new();

    private readonly RunRegistry _registry;
    private readonly SnapshotServer _snapshots;

    /// <summary>Initializes a new instance of the <see cref="RunBindingFilter"/> class.</summary>
    /// <param name="registry">The runs.</param>
    /// <param name="snapshots">Serves the snapshot of a connection.</param>
    public RunBindingFilter(RunRegistry registry, SnapshotServer snapshots)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
    }

    /// <inheritdoc />
    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var apiKey = context.Context.GetKey();
        await next(context);
        if (apiKey == Guid.Empty || ChannelOf(context.Hub) is not { } channel)
        {
            return;
        }

        var connectionId = context.Context.ConnectionId;
        try
        {
            await _snapshots.ServeAsync(
                apiKey,
                channel,
                connectionId,
                context.Context.GetSnapshotBatchSize(),
                token => context.Hub.Groups.AddToGroupAsync(connectionId, RunGroups.Of(apiKey), token),
                context.Context.ConnectionAborted);
        }
        catch (Exception defect)
        {
            // SignalR closes a connection whose connect failed without the hub's disconnect.
            await context.Hub.OnDisconnectedAsync(defect);
            throw;
        }

        context.Context.Items[KeyItem] = apiKey;
        _registry.ConnectionJoined(apiKey);
    }

    /// <inheritdoc />
    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (context.Context.Items.Remove(KeyItem, out var apiKey) && apiKey is Guid key)
        {
            _registry.ConnectionLeft(key);
        }

        return next(context, exception);
    }

    private static string? ChannelOf(Hub hub) => (hub as IHubIdentity)?.Hub switch
    {
        HubKind.TimeTable => ChannelNames.Timetable,
        HubKind.Trading => ChannelNames.Trading,
        HubKind.Scoreboard => ChannelNames.Scoreboard,
        HubKind.Incident => ChannelNames.Incident,
        _ => null,
    };
}
