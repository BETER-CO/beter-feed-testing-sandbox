#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>The fault directives of a case script, as <c>schemas/case/case.schema.json</c> names them.</summary>
internal static class Directives
{
    /// <summary>Closes the connections of the run's key on the named channels.</summary>
    public const string ConnectionDrop = "connectionDrop";

    /// <summary>Silences <c>OnHeartbeat</c> for the run's key on the named channels.</summary>
    public const string HeartbeatStop = "heartbeatStop";

    /// <summary>Ends the silence a <see cref="HeartbeatStop"/> of the run began on the named channels.</summary>
    public const string HeartbeatResume = "heartbeatResume";

    /// <summary>The event a directive may wait for in place of an offset.</summary>
    public const string SnapshotServed = "snapshotServed";

    /// <summary>Tells whether a word names a directive.</summary>
    /// <param name="directive">The word.</param>
    /// <returns>True for one of the three directives.</returns>
    public static bool IsKnown(string? directive) => directive is ConnectionDrop or HeartbeatStop or HeartbeatResume;
}
