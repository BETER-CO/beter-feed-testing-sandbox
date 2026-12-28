#nullable enable

using System.Text.Json;

namespace Beter.Feed.TestingSandbox.Server.Api;

/// <summary>The checks of a recovery request that need no run.</summary>
internal static class RecoveryRequest
{
    /// <summary>Reads the key a request presents, as the hubs read it.</summary>
    /// <param name="presented">The value of the <c>ApiKey</c> header; null for none.</param>
    /// <returns>The key, or null for a value that is no GUID or is the empty one.</returns>
    public static Guid? KeyOf(string? presented) =>
        Guid.TryParse(presented, out var apiKey) && apiKey != Guid.Empty ? apiKey : null;

    /// <summary>Reads the match a posted body names.</summary>
    /// <param name="body">The posted body; undefined for one that is not JSON.</param>
    /// <param name="refused">Why the body is refused; null for a body that is read.</param>
    /// <returns>The match id; the empty GUID for a refused body.</returns>
    public static Guid MatchOf(JsonElement body, out RecoveryResponse? refused)
    {
        refused = null;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("matchId", out var named))
        {
            refused = new RecoveryResponse("MISSING_MATCH_ID", "The body is a JSON object with the property matchId.");
            return Guid.Empty;
        }

        var text = named.ValueKind == JsonValueKind.String ? named.GetString() : null;
        if (text is { Length: 0 })
        {
            refused = new RecoveryResponse("EMPTY_MATCH_ID", "matchId is empty.");
            return Guid.Empty;
        }

        if (!Guid.TryParseExact(text, "D", out var matchId))
        {
            refused = new RecoveryResponse("INVALID_UUID", "matchId is not a UUID.");
        }

        return matchId;
    }
}
