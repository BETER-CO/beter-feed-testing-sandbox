#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>What a recovery request sends of one match on one channel.</summary>
/// <param name="Message">The message: the kept items of the match, each with <c>msgType</c> 5 and the offset it was last sent with.</param>
/// <param name="ScriptIndexes">Per item, the script entry whose State it carries; null for the case's initial state.</param>
internal sealed record RecoveryMessage(PlaybackMessage Message, IReadOnlyList<int?> ScriptIndexes);
