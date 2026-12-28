#nullable enable

using System.Text.Json.Serialization;

namespace Beter.Feed.TestingSandbox.Server.Api;

/// <summary>The answer of <c>POST /feed/Recovery/v1/recovery-request</c>, in the form the feed gives it.</summary>
/// <param name="Code">The code of the feed: <c>SUCCESS</c>, or why the request is refused.</param>
/// <param name="Error">What is wrong with a refused request; absent from the answer of a served one.</param>
internal sealed record RecoveryResponse(
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null);
