#nullable enable

using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Server.SignalR.Hubs.V1;
using Microsoft.AspNetCore.SignalR;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// Refuses every request to a feed hub that presents a key a <c>connectionHold</c> holds away
/// from that hub: the connection of the request is aborted before SignalR takes it, so the
/// client receives no HTTP answer, as from a feed host that is draining. The negotiate request,
/// the WebSocket request and the requests of the other transports are refused alike. It runs
/// after routing, which names the hub of the request.
/// </summary>
internal sealed class ConnectionHoldMiddleware
{
    private const string ApiKeyParameter = "ApiKey";

    private readonly RequestDelegate _next;
    private readonly RunFaults _faults;

    /// <summary>Initializes a new instance of the <see cref="ConnectionHoldMiddleware"/> class.</summary>
    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="faults">Knows the holds.</param>
    public ConnectionHoldMiddleware(RequestDelegate next, RunFaults faults)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _faults = faults ?? throw new ArgumentNullException(nameof(faults));
    }

    /// <summary>Aborts a request to a held hub, or passes the request on.</summary>
    /// <param name="context">The request.</param>
    /// <returns>The rest of the pipeline, or nothing for a refused request.</returns>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.GetEndpoint()?.Metadata.GetMetadata<HubMetadata>() is { } hub
            && ChannelOf(hub.HubType) is { } channel
            && KeyOf(context.Request) is { } apiKey
            && _faults.IsHeld(apiKey, channel))
        {
            context.Abort();
            return Task.CompletedTask;
        }

        return _next(context);
    }

    private static string? ChannelOf(Type hub)
    {
        if (hub == typeof(TimeTableHub))
        {
            return ChannelNames.Timetable;
        }

        if (hub == typeof(TradingHub))
        {
            return ChannelNames.Trading;
        }

        if (hub == typeof(ScoreboardHub))
        {
            return ChannelNames.Scoreboard;
        }

        return hub == typeof(IncidentHub) ? ChannelNames.Incident : null;
    }

    /// <summary>The key a request presents, in a header or in the query, as the hubs read it.</summary>
    private static Guid? KeyOf(HttpRequest request)
    {
        string? presented = request.Headers[ApiKeyParameter];
        if (string.IsNullOrEmpty(presented))
        {
            presented = request.Query[ApiKeyParameter].FirstOrDefault();
        }

        return Guid.TryParse(presented, out var apiKey) && apiKey != Guid.Empty ? apiKey : null;
    }
}
