#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// One open hub connection presenting a key, as the run output names it: the connection id
/// the hub assigned, the channel, the hub protocol and the snapshot batch size. Nothing of
/// the client is kept: no address, no header and no user agent.
/// </summary>
internal sealed class RunConnection
{
    private bool _closed;

    /// <summary>Initializes a new instance of the <see cref="RunConnection"/> class.</summary>
    /// <param name="connectionId">The connection id the hub assigned.</param>
    /// <param name="apiKey">The connection's key.</param>
    /// <param name="channel">The connection's channel.</param>
    /// <param name="protocol">The hub protocol, <c>json</c> or <c>messagepack</c>.</param>
    /// <param name="snapshotBatchSize">The batch size the connection named; null for none.</param>
    public RunConnection(string connectionId, Guid apiKey, string channel, string protocol, int? snapshotBatchSize)
    {
        ConnectionId = connectionId;
        ApiKey = apiKey;
        Channel = channel;
        Protocol = protocol;
        SnapshotBatchSize = snapshotBatchSize;
    }

    /// <summary>Gets the connection id the hub assigned.</summary>
    public string ConnectionId { get; }

    /// <summary>Gets the connection's key.</summary>
    public Guid ApiKey { get; }

    /// <summary>Gets the connection's channel.</summary>
    public string Channel { get; }

    /// <summary>Gets the hub protocol, <c>json</c> or <c>messagepack</c>.</summary>
    public string Protocol { get; }

    /// <summary>Gets the batch size the connection named; null for none.</summary>
    public int? SnapshotBatchSize { get; }

    /// <summary>Gets or sets a value indicating whether the connection has its snapshot and receives the messages of its key.</summary>
    public bool Bound { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the sandbox closed the connection: a
    /// <c>connectionDrop</c>, or a snapshot the connection did not take in time.
    /// </summary>
    public bool Dropped { get; set; }

    /// <summary>Gets a value indicating whether the connection has closed.</summary>
    public bool IsClosed => Volatile.Read(ref _closed);

    /// <summary>The connection has closed: no run takes it up after this.</summary>
    public void Close() => Volatile.Write(ref _closed, true);
}
