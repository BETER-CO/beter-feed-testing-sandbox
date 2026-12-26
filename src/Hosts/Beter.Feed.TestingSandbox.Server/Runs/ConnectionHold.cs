#nullable enable

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// One <c>connectionHold</c> a run fired, as <c>summary.connectionHolds</c> of the manifest
/// lists it. It is read and changed under the gate of its run only.
/// </summary>
internal sealed class ConnectionHold
{
    private readonly HashSet<string> _held;
    private readonly HashSet<string> _closed;
    private readonly HashSet<string> _awaited = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="ConnectionHold"/> class.</summary>
    /// <param name="scriptIndex">The script index of the directive.</param>
    /// <param name="channels">The channels the directive names.</param>
    /// <param name="heldAt">The instant the directive fired.</param>
    /// <param name="closed">The channels on which the hold closed a connection.</param>
    public ConnectionHold(int scriptIndex, IReadOnlyList<string> channels, DateTimeOffset heldAt, IEnumerable<string> closed)
    {
        ScriptIndex = scriptIndex;
        Channels = channels;
        HeldAt = heldAt;
        _held = new HashSet<string>(channels, StringComparer.Ordinal);
        _closed = new HashSet<string>(closed, StringComparer.Ordinal);
    }

    /// <summary>Gets the script index of the directive.</summary>
    public int ScriptIndex { get; }

    /// <summary>Gets the channels the directive names.</summary>
    public IReadOnlyList<string> Channels { get; }

    /// <summary>Gets the instant the directive fired.</summary>
    public DateTimeOffset HeldAt { get; }

    /// <summary>Gets the instant the last of the channels was released; null while one is held.</summary>
    public DateTimeOffset? ReleasedAt { get; private set; }

    /// <summary>
    /// Gets the instant the script clock ran again after the release; null until then.
    /// </summary>
    public DateTimeOffset? ReturnedAt { get; private set; }

    /// <summary>
    /// Gets the channels the hold closed a connection on, once the last of its channels is
    /// released: the script clock waits for a connection to come back on each.
    /// </summary>
    public IReadOnlyCollection<string> Awaited => _awaited;

    /// <summary>
    /// A <c>connectionRelease</c> of the run fired. The release of the last channel of the
    /// hold is its release instant, and from it the closed channels are waited for.
    /// </summary>
    /// <param name="channels">The channels the release names.</param>
    /// <param name="at">The instant it fired.</param>
    public void Release(IEnumerable<string> channels, DateTimeOffset at)
    {
        _held.ExceptWith(channels);
        if (_held.Count == 0 && ReleasedAt is null)
        {
            ReleasedAt = at;
            _awaited.UnionWith(_closed);
        }
    }

    /// <summary>The connections a release waited on are back.</summary>
    /// <param name="at">The instant.</param>
    public void Return(DateTimeOffset at)
    {
        _awaited.Clear();
        if (ReleasedAt is not null)
        {
            ReturnedAt ??= at;
        }
    }
}
