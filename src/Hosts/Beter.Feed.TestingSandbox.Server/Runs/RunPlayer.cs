#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// Plays the script of a run on its clock: entry i is due at <c>startedAt + at / acceleration</c>.
/// The case's <c>initialState</c> goes out first, when the clock has started and the script
/// is read. Every send happens under the gate of the run's key, and the run keeps the state
/// its messages leave and writes each message it sends to its transcript, once per
/// connection that receives it. A directive entry due at an offset fires then, under the
/// same gate; a silence or a hold a run leaves open ends with the run. After a
/// <c>connectionRelease</c> the clock stands still until the connections the hold closed are
/// back, and in a <c>recoveryWait</c> until a recovery request has been served, and every
/// later entry is due later by that time. A case that cannot be played,
/// or an output that cannot be written, ends the run <c>failed</c>; the playback itself
/// never throws.
/// </summary>
internal sealed partial class RunPlayer
{
    /// <summary>The error of an <c>onConnect</c> run no connection joined in time.</summary>
    public const string NoConnectionJoined = "no connection joined";

    /// <summary>The error of a run whose consumer did not come back in time after a <c>connectionRelease</c>.</summary>
    public const string NoConnectionReturned = "no connection returned";

    /// <summary>The error of a run no recovery request was served for in time in a <c>recoveryWait</c>.</summary>
    public const string NoRecoveryRequest = "no recovery request";

    /// <summary>The start of the error of a run whose output cannot be written.</summary>
    public const string OutputNotWrittenPrefix = "the run output cannot be written: ";

    /// <summary>The longest single delay; a longer wait is taken in slices of it.</summary>
    private static readonly TimeSpan Slice = TimeSpan.FromDays(1);

    private readonly TimeProvider _time;
    private readonly IPlaybackSender _sender;
    private readonly OffsetSequence _offsets;
    private readonly RunGates _gates;
    private readonly RunFaults _faults;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="RunPlayer"/> class.</summary>
    /// <param name="time">The clock of the delays and timestamps.</param>
    /// <param name="sender">Sends the rewritten entries.</param>
    /// <param name="offsets">The offset counter of the container.</param>
    /// <param name="gates">The gates of the keys.</param>
    /// <param name="faults">Fires the directives.</param>
    /// <param name="logger">The logger.</param>
    public RunPlayer(TimeProvider time, IPlaybackSender sender, OffsetSequence offsets, RunGates gates, RunFaults faults, ILogger logger)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _offsets = offsets ?? throw new ArgumentNullException(nameof(offsets));
        _gates = gates ?? throw new ArgumentNullException(nameof(gates));
        _faults = faults ?? throw new ArgumentNullException(nameof(faults));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The error of a run whose output cannot be written.</summary>
    /// <param name="fault">What the file system answered.</param>
    /// <returns>The error.</returns>
    public static string OutputNotWritten(string fault) => OutputNotWrittenPrefix + fault;

    /// <summary>
    /// Plays a run to its end: waits for the clock to start, reads the script, sends every
    /// entry when due and ends the run <c>completed</c>, or <c>failed</c> with the cause.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="load">Reads the run's script; it runs off the caller's thread.</param>
    /// <returns>The playback; it completes when the run is terminal and never fails.</returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any defect of a case or of a send ends the run failed; the host keeps running.")]
    public async Task PlayAsync(Run run, Func<CancellationToken, Task<CaseScript>> load)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(load);
        var token = run.Stopping;
        var loading = Task.Run(() => load(token), CancellationToken.None);
        run.AttachScript(loading);
        try
        {
            if (!await WaitForStartAsync(run, loading, token))
            {
                return;
            }

            var script = await loading;
            await PlayEntriesAsync(run, script, token);
            await CompleteAsync(run, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopped: the run is already terminal.
        }
        catch (Exception exception)
        {
            if (run.TryFail(_time.GetUtcNow(), exception.Message))
            {
                LogFailed(_logger, run.RunId, exception);
            }
        }
        finally
        {
            _faults.Ended(run);

            // The script holds the parsed case file; it is released once the run is over, or
            // once a read still under way when the run ended is done.
            // A read that fails after the run ended has its fault observed here.
            _ = ReleaseAsync(run, loading);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId} failed.")]
    private static partial void LogFailed(ILogger logger, string runId, Exception exception);

    /// <summary>An instant some milliseconds after another, or the last instant there is.</summary>
    private static DateTimeOffset Later(DateTimeOffset instant, double milliseconds) =>
        milliseconds < (DateTimeOffset.MaxValue - instant).TotalMilliseconds
            ? instant + TimeSpan.FromMilliseconds(milliseconds)
            : DateTimeOffset.MaxValue;

    /// <summary>Ends the playback of a run whose output cannot be written.</summary>
    private static void ThrowIfNotWritten(Run run)
    {
        if (run.Output.Fault is { } fault)
        {
            throw new IOException(OutputNotWritten(fault));
        }
    }

    /// <summary>
    /// Ends a run whose last entry is sent, under the gate of its key: a recovery request
    /// that is being served then has all its messages on the output before it is sealed.
    /// </summary>
    private async Task CompleteAsync(Run run, CancellationToken token)
    {
        var gate = _gates.Of(run.ApiKey);
        await gate.WaitAsync(token);
        try
        {
            var now = _time.GetUtcNow();
            run.Output.Connected(_faults.BoundOf(run.ApiKey), now);
            ThrowIfNotWritten(run);
            run.TryComplete(now);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Disposes the script under the gate of the run's key: a connect that reads the
    /// <c>initialState</c> of a run it found playing holds that gate while it does.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The fault of a read is the run's failure, reported there; here it is only observed.")]
    private async Task ReleaseAsync(Run run, Task<CaseScript> loading)
    {
        CaseScript script;
        try
        {
            script = await loading.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }

        var gate = _gates.Of(run.ApiKey);
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            script.Dispose();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> WaitForStartAsync(Run run, Task<CaseScript> loading, CancellationToken token)
    {
        if (run.Started.IsCompleted)
        {
            return true;
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timeout = DelayUntilAsync(Later(run.CreatedAt, run.WaitTimeout.TotalMilliseconds), waiting.Token);
        var first = await Task.WhenAny(run.Started, timeout, loading);
        if (first == loading)
        {
            await loading;
            await Task.WhenAny(run.Started, timeout);
        }

        await waiting.CancelAsync();
        token.ThrowIfCancellationRequested();
        if (run.Started.IsCompleted)
        {
            return true;
        }

        return !run.TryFail(_time.GetUtcNow(), NoConnectionJoined) && run.Started.IsCompleted;
    }

    /// <summary>Waits until an instant of the clock, however far off, in slices no delay refuses.</summary>
    private async Task DelayUntilAsync(DateTimeOffset due, CancellationToken token)
    {
        for (var wait = due - _time.GetUtcNow(); wait > TimeSpan.Zero; wait = due - _time.GetUtcNow())
        {
            await Task.Delay(wait < Slice ? wait : Slice, _time, token);
        }
    }

    private async Task PlayEntriesAsync(Run run, CaseScript script, CancellationToken token)
    {
        var startedAt = run.StartedAt ?? throw new InvalidOperationException("The script clock has not started.");
        var gate = _gates.Of(run.ApiKey);
        RunFeed feed;
        await gate.WaitAsync(token);
        try
        {
            feed = await RunFeed.OfAsync(run, script, _offsets, _sender, _faults, _time, token);
        }
        finally
        {
            gate.Release();
        }

        ThrowIfNotWritten(run);

        // The time the clock stood still after the releases and in the recovery waits so far.
        var paused = TimeSpan.Zero;
        foreach (var entry in script.Timeline)
        {
            var due = Later(startedAt + paused, entry.At / run.Acceleration);
            await DelayUntilAsync(due, token);

            token.ThrowIfCancellationRequested();
            var fired = false;
            await gate.WaitAsync(token);
            try
            {
                if (entry.IsDirective)
                {
                    // A connection the directive closes is on the timeline before its close.
                    run.Output.Connected(_faults.BoundOf(run.ApiKey), _time.GetUtcNow());
                    fired = await _faults.FireAsync(run, entry);
                }
                else
                {
                    feed.Rewriter.Paused = (long)paused.TotalMilliseconds;
                    var message = feed.Rewriter.Rewrite(entry);
                    feed.State.Apply(message, entry.Index);
                    run.Output.Played(message);

                    // The receivers are those bound when the send began: one that closes meanwhile is on the timeline first.
                    var bound = _faults.BoundOf(run.ApiKey);
                    run.Output.Connected(bound, _time.GetUtcNow());
                    await _sender.SendAsync(run.ApiKey, message, token);
                    run.Output.Sent(_time.GetUtcNow(), bound, entry.Index, message);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new InvalidDataException(
                    string.Create(CultureInfo.InvariantCulture, $"script entry {entry.Index}: {exception.Message}"),
                    exception);
            }
            finally
            {
                gate.Release();
            }

            ThrowIfNotWritten(run);
            if (fired && entry.Directive is Directives.ConnectionRelease or Directives.RecoveryWait)
            {
                // Outside the gate: a connection that comes back takes its snapshot, and a recovery request is served, under it.
                paused += entry.Directive == Directives.ConnectionRelease
                    ? await WaitForReturnAsync(run, due, token)
                    : await WaitForRecoveryAsync(run, due, token);
                ThrowIfNotWritten(run);
            }
        }
    }

    /// <summary>
    /// Holds the script clock after a <c>connectionRelease</c> until every channel on which
    /// the hold closed a connection has a connection of the key with its snapshot.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="released">The instant the release was due: the clock stands still from it.</param>
    /// <param name="token">Cancelled when the run is stopped.</param>
    /// <returns>How long the clock stood still; zero when the hold closed no connection.</returns>
    /// <exception cref="TimeoutException">No such connection within the run's wait timeout.</exception>
    private async Task<TimeSpan> WaitForReturnAsync(Run run, DateTimeOffset released, CancellationToken token)
    {
        var awaited = run.AwaitedChannels();
        if (awaited.Count == 0)
        {
            run.Returned(_time.GetUtcNow());
            return TimeSpan.Zero;
        }

        // The clock stands still from the instant the release was due; the timeout runs from
        // now, the instant it fired, so a release that fired late leaves the consumer its whole wait.
        run.Stands(released);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var back = _faults.ReturnedAsync(run.ApiKey, awaited, waiting.Token);
        var timeout = DelayUntilAsync(Later(_time.GetUtcNow(), run.WaitTimeout.TotalMilliseconds), waiting.Token);
        await Task.WhenAny(back, timeout);
        await waiting.CancelAsync();
        token.ThrowIfCancellationRequested();
        if (!back.IsCompletedSuccessfully)
        {
            throw new TimeoutException(NoConnectionReturned);
        }

        var now = _time.GetUtcNow();
        run.Returned(now);
        return now > released ? now - released : TimeSpan.Zero;
    }

    /// <summary>
    /// Holds the script clock in a <c>recoveryWait</c> until a recovery request for a match of
    /// the run has been served.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="due">The instant the directive was due: the clock stands still from it.</param>
    /// <param name="token">Cancelled when the run is stopped.</param>
    /// <returns>How long the clock stood still; zero when the wait took a request served before it.</returns>
    /// <exception cref="TimeoutException">No request within the run's wait timeout.</exception>
    private async Task<TimeSpan> WaitForRecoveryAsync(Run run, DateTimeOffset due, CancellationToken token)
    {
        if (run.OpenRecoveryWait() is not { } wait)
        {
            return TimeSpan.Zero;
        }

        run.Stands(due);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timeUp = DelayUntilAsync(Later(wait.WaitingAt, run.WaitTimeout.TotalMilliseconds), waiting.Token);
        await Task.WhenAny(wait.Served, timeUp);
        await waiting.CancelAsync();
        token.ThrowIfCancellationRequested();
        if (!wait.Served.IsCompleted)
        {
            // A request being served when the time is up still counts: it holds the gate until its
            // messages are sent. The run fails under the gate, so a later request finds it over.
            var gate = _gates.Of(run.ApiKey);
            await gate.WaitAsync(token);
            try
            {
                if (!wait.Served.IsCompleted)
                {
                    var timeout = new TimeoutException(NoRecoveryRequest);
                    if (run.TryFail(_time.GetUtcNow(), timeout.Message))
                    {
                        LogFailed(_logger, run.RunId, timeout);
                    }

                    throw timeout;
                }
            }
            finally
            {
                gate.Release();
            }
        }

        var now = _time.GetUtcNow();
        run.Runs(now);
        return now > due ? now - due : TimeSpan.Zero;
    }
}
