#nullable enable

using Beter.Feed.TestingSandbox.Common.Enums;

namespace Beter.Feed.TestingSandbox.Server.Services.Heartbeats;

/// <summary>Tells which connections of a hub receive no <c>OnHeartbeat</c> at the moment.</summary>
public interface IHeartbeatSilence
{
    /// <summary>The connections of a hub whose heartbeat a run has stopped.</summary>
    /// <param name="hub">The hub.</param>
    /// <returns>The connection ids; empty when every connection of the hub beats.</returns>
    IReadOnlyList<string> SilentConnections(HubKind hub);
}
