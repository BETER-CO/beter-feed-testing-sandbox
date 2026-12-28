#nullable enable

using System.Text.Json;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>One entry of a case script, as the player schedules it.</summary>
/// <param name="Index">The zero-based position of the entry in <c>script</c>.</param>
/// <param name="At">The offset from the case start, in milliseconds of feed time; 0 for a directive that waits for an event.</param>
/// <param name="Channel">The channel of a message entry; null for a directive.</param>
/// <param name="MessageType">The <c>messageType</c> of a message entry; null for a directive.</param>
/// <param name="Directive">The directive of a directive entry; null for a message.</param>
/// <param name="Value">The <c>value</c> of a message entry; <see cref="JsonValueKind.Undefined"/> for a directive.</param>
internal sealed record ScriptEntry(int Index, long At, string? Channel, string? MessageType, string? Directive, JsonElement Value)
{
    /// <summary>Gets a value indicating whether the entry is a fault directive.</summary>
    public bool IsDirective => Directive is not null;

    /// <summary>Gets the channels a directive applies to; empty for a message and for a directive that names none.</summary>
    public IReadOnlyList<string> Channels { get; init; } = [];

    /// <summary>
    /// Gets the snapshot batch a directive waits for in place of <see cref="At"/>: it fires
    /// once a connection on one of its channels has been sent that batch of its snapshot.
    /// Null for an entry due at <see cref="At"/>.
    /// </summary>
    public int? AfterBatch { get; init; }
}
