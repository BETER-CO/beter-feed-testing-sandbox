#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>Sends a rewritten entry to every connection that presents a run's key, and a snapshot to one connection.</summary>
internal interface IPlaybackSender
{
    /// <summary>Sends one entry.</summary>
    /// <param name="apiKey">The run's key.</param>
    /// <param name="message">The rewritten entry.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>The send.</returns>
    Task SendAsync(Guid apiKey, PlaybackMessage message, CancellationToken cancellationToken);

    /// <summary>Sends one <c>OnUpdate</c> event of a snapshot to one connection.</summary>
    /// <param name="connectionId">The connection.</param>
    /// <param name="message">The event: an array of the channel's model, empty to end the snapshot.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>The send.</returns>
    Task SendToConnectionAsync(string connectionId, PlaybackMessage message, CancellationToken cancellationToken);
}
