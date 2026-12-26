using System.Collections;
using System.Collections.Concurrent;
using Beter.Feed.TestingSandbox.Common.Constants;
using Beter.Feed.TestingSandbox.Consumer.Sinks;
using Beter.Feed.TestingSandbox.Models;
using Beter.Feed.TestingSandbox.Models.TradingInfos;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// Keeps the first message the sample consumer received per hub and hub method, the item
/// count of every non-empty <c>OnUpdate</c> per hub, per match the trading message of the
/// highest offset, per hub the <c>msgType</c> and offset of every item in arrival order
/// with the count of the empty <c>OnUpdate</c> messages, each the end of a snapshot, and per
/// hub the arrival time of every <c>OnHeartbeat</c> and of every non-empty <c>OnUpdate</c>,
/// and the <c>sportId</c> and <c>msgType</c> of the items of every non-empty trading <c>OnUpdate</c>.
/// </summary>
public sealed class RecordingSink : IFeedMessageSink
{
    private readonly ConcurrentDictionary<(string Channel, string Method), TaskCompletionSource<object>> _first = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<int>> _updates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TradingInfoModel> _lastTrading = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<(int MsgType, long Offset)>> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _endedSnapshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _heartbeats = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _updateArrivals = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(int? SportId, int MsgType)[]> _tradingUpdates = new();

    /// <summary>Gets the trading message of the highest offset the consumer received, per match.</summary>
    public IReadOnlyDictionary<string, TradingInfoModel> LastTrading => _lastTrading;

    /// <summary>Gets the <c>sportId</c> and the <c>msgType</c> of the items of every non-empty trading update, in arrival order.</summary>
    public IReadOnlyList<(int? SportId, int MsgType)[]> TradingUpdates => _tradingUpdates.ToArray();

    /// <summary>Counts the items of a collection payload.</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The number of items.</returns>
    public static int CountOf(object payload) => ((IEnumerable)payload).Cast<object>().Count();

    public Task HandleAsync(string channel, string method, object payload)
    {
        Entry(channel, method).TrySetResult(payload);
        if (method == HubMethods.OnHeartbeat)
        {
            _heartbeats.GetOrAdd(channel, _ => new ConcurrentQueue<DateTimeOffset>()).Enqueue(DateTimeOffset.UtcNow);
        }

        if (method == HubMethods.OnUpdate && CountOf(payload) is var count and > 0)
        {
            _updates.GetOrAdd(channel, _ => new ConcurrentQueue<int>()).Enqueue(count);
            _updateArrivals.GetOrAdd(channel, _ => new ConcurrentQueue<DateTimeOffset>()).Enqueue(DateTimeOffset.UtcNow);
        }

        if (method == HubMethods.OnUpdate)
        {
            var items = _items.GetOrAdd(channel, _ => new ConcurrentQueue<(int MsgType, long Offset)>());
            foreach (var item in ((IEnumerable)payload).OfType<IFeedMessage>())
            {
                items.Enqueue((item.MsgType, item.Offset));
            }

            if (CountOf(payload) == 0)
            {
                _endedSnapshots.AddOrUpdate(channel, 1, (_, ended) => ended + 1);
            }
        }

        if (method == HubMethods.OnUpdate && channel == ChannelNames.Trading)
        {
            var update = ((IEnumerable)payload).OfType<TradingInfoModel>().Select(item => (item.SportId, item.MsgType)).ToArray();
            if (update.Length > 0)
            {
                _tradingUpdates.Enqueue(update);
            }

            foreach (var item in ((IEnumerable)payload).OfType<TradingInfoModel>())
            {
                _lastTrading.AddOrUpdate(item.Id, item, (_, kept) => item.Offset >= kept.Offset ? item : kept);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>The item counts of the non-empty updates of a hub, in arrival order.</summary>
    /// <param name="channel">The hub.</param>
    /// <returns>The counts.</returns>
    public IReadOnlyList<int> UpdateCounts(string channel) =>
        _updates.TryGetValue(channel, out var counts) ? counts.ToArray() : [];

    /// <summary>The <c>msgType</c> and the offset of every item a hub delivered, in arrival order.</summary>
    /// <param name="channel">The hub.</param>
    /// <returns>The items.</returns>
    public IReadOnlyList<(int MsgType, long Offset)> Items(string channel) =>
        _items.TryGetValue(channel, out var items) ? items.ToArray() : [];

    /// <summary>The number of empty <c>OnUpdate</c> messages of a hub: the snapshots it ended.</summary>
    /// <param name="channel">The hub.</param>
    /// <returns>The count.</returns>
    public int EndedSnapshots(string channel) => _endedSnapshots.GetValueOrDefault(channel);

    /// <summary>The arrival times of the heartbeats of a hub, by the clock of the test, in arrival order.</summary>
    /// <param name="channel">The hub.</param>
    /// <returns>The arrival times.</returns>
    public IReadOnlyList<DateTimeOffset> Heartbeats(string channel) =>
        _heartbeats.TryGetValue(channel, out var arrivals) ? arrivals.ToArray() : [];

    /// <summary>The arrival times of the non-empty updates of a hub, by the clock of the test, in arrival order.</summary>
    /// <param name="channel">The hub.</param>
    /// <returns>The arrival times.</returns>
    public IReadOnlyList<DateTimeOffset> UpdateArrivals(string channel) =>
        _updateArrivals.TryGetValue(channel, out var arrivals) ? arrivals.ToArray() : [];

    /// <summary>Waits for the first message of a hub method on a hub.</summary>
    /// <param name="channel">The hub.</param>
    /// <param name="method">The hub method.</param>
    /// <param name="patience">How long to wait.</param>
    /// <returns>The payload of the message.</returns>
    public Task<object> First(string channel, string method, TimeSpan patience) =>
        Entry(channel, method).Task.WaitAsync(patience);

    private TaskCompletionSource<object> Entry(string channel, string method) => _first.GetOrAdd(
        (channel, method),
        _ => new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously));
}
