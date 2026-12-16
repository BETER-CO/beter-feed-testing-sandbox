#nullable enable

using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Common.Enums;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>The channel names of the four feed hubs.</summary>
internal static class RunChannels
{
    /// <summary>The channel a hub serves.</summary>
    /// <param name="hub">The hub.</param>
    /// <returns>The channel name; null for a hub that is not a feed hub.</returns>
    public static string? Of(HubKind hub) => hub switch
    {
        HubKind.TimeTable => ChannelNames.Timetable,
        HubKind.Trading => ChannelNames.Trading,
        HubKind.Scoreboard => ChannelNames.Scoreboard,
        HubKind.Incident => ChannelNames.Incident,
        _ => null,
    };
}
