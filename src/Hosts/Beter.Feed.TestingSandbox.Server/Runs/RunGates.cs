#nullable enable

using System.Collections.Concurrent;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// One gate per feed <c>ApiKey</c>. Whoever sends to the connections of a key, a run playing
/// an entry or a hub serving a snapshot, holds the gate of the key while it does, so a
/// snapshot is the state of the key's runs at one moment and no entry goes out while a
/// snapshot streams. A gate is never disposed: a playback or a connect that outlives the host
/// still releases the gate it holds.
/// </summary>
internal sealed class RunGates
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    /// <summary>The gate of a key; it is made on first use and kept for the life of the host.</summary>
    /// <param name="apiKey">The key.</param>
    /// <returns>The gate, taken by one holder at a time.</returns>
    public SemaphoreSlim Of(Guid apiKey) => _gates.GetOrAdd(apiKey, static _ => new SemaphoreSlim(1, 1));
}
