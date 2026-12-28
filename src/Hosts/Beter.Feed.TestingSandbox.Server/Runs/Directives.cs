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

    /// <summary>
    /// Closes the connections of the run's key on the named channels and refuses every connect
    /// of that key on them until the run's <see cref="ConnectionRelease"/> or the end of the run.
    /// </summary>
    public const string ConnectionHold = "connectionHold";

    /// <summary>Ends the refusal a <see cref="ConnectionHold"/> of the run began on the named channels.</summary>
    public const string ConnectionRelease = "connectionRelease";

    /// <summary>
    /// Has every connect snapshot from here on treat the matches the run holds at that moment
    /// as past the retention. It names no channels.
    /// </summary>
    public const string RetentionEnd = "retentionEnd";

    /// <summary>
    /// Holds the script clock until a recovery request for a match of the run has been
    /// served. It names no channels.
    /// </summary>
    public const string RecoveryWait = "recoveryWait";

    /// <summary>The event a directive may wait for in place of an offset.</summary>
    public const string SnapshotServed = "snapshotServed";

    /// <summary>Tells whether a word names a directive.</summary>
    /// <param name="directive">The word.</param>
    /// <returns>True for one of the seven directives.</returns>
    public static bool IsKnown(string? directive) =>
        directive is ConnectionDrop or HeartbeatStop or HeartbeatResume or ConnectionHold or ConnectionRelease || NamesNoChannels(directive);

    /// <summary>Tells whether a directive fires at an offset only and never waits for an event.</summary>
    /// <param name="directive">The directive.</param>
    /// <returns>True for a connection hold and release, and for a directive that names no channels.</returns>
    public static bool TakesAtOnly(string? directive) => directive is ConnectionHold or ConnectionRelease || NamesNoChannels(directive);

    /// <summary>Tells whether a directive acts on the run as a whole and names no channels.</summary>
    /// <param name="directive">The directive.</param>
    /// <returns>True for <see cref="RetentionEnd"/> and <see cref="RecoveryWait"/>.</returns>
    public static bool NamesNoChannels(string? directive) => directive is RetentionEnd or RecoveryWait;
}
