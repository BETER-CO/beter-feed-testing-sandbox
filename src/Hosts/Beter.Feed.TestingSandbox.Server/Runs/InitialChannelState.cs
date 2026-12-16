#nullable enable

using System.Text.Json;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>The state of one match on one channel at offset 0 of a case, from <c>initialState</c>.</summary>
/// <param name="Match">The zero-based position of the match in <c>initialState.matches</c>.</param>
/// <param name="Channel">The channel.</param>
/// <param name="Items">The items as the feed carries them: one State, or every incident so far.</param>
internal sealed record InitialChannelState(int Match, string Channel, IReadOnlyList<JsonElement> Items);
