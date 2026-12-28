#nullable enable

using System.Text.Json.Nodes;
using Beter.Feed.TestingSandbox.Server.Api;
using Beter.Feed.TestingSandbox.Server.Cases;

namespace Beter.Feed.TestingSandbox.Server.Runs;

/// <summary>
/// One run of one case: what it was started with, its status, its manifest and its output.
/// The status moves <c>waiting</c>, <c>playing</c>, then one of <c>completed</c>,
/// <c>stopped</c> and <c>failed</c>, and never leaves a terminal status. Every status change
/// writes its line to the timeline and rewrites <c>run.json</c> before a reader of the run
/// sees the new status.
/// </summary>
internal sealed class Run : IDisposable
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<Task<CaseScript>> _script = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CaseSummary _summary;
    private readonly List<(ScriptEntry directive, DateTimeOffset at)> _directives = [];
    private readonly List<ConnectionHold> _holds = [];
    private readonly List<RecoveryWait> _recoveryWaits = [];

    /// <summary>The instants of the recovery requests served and taken by no <c>recoveryWait</c> yet.</summary>
    private readonly Queue<DateTimeOffset> _recoveries = [];
    private TimeSpan _stood = TimeSpan.Zero;
    private DateTimeOffset? _standsSince;
    private string _status = RunStatus.Waiting;
    private string? _error;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="Run"/> class, <c>waiting</c>.</summary>
    /// <param name="runId">The run id.</param>
    /// <param name="apiKey">The key that binds the run.</param>
    /// <param name="playedCase">The case the run plays.</param>
    /// <param name="acceleration">The acceleration of the script clock.</param>
    /// <param name="start">When the script clock starts, <see cref="RunStart"/>.</param>
    /// <param name="waitTimeout">How long an <c>onConnect</c> run waits for a first connection.</param>
    /// <param name="sandboxVersion">The sandbox version the manifest names.</param>
    /// <param name="createdAt">The creation instant.</param>
    /// <param name="output">The output of the run; null for one that keeps the figures and writes no file.</param>
    public Run(
        string runId,
        Guid apiKey,
        CaseEntry playedCase,
        double acceleration,
        string start,
        TimeSpan waitTimeout,
        string sandboxVersion,
        DateTimeOffset createdAt,
        RunOutput? output = null)
    {
        ArgumentNullException.ThrowIfNull(playedCase);
        RunId = runId;
        ApiKey = apiKey;
        Case = playedCase;
        _summary = playedCase.Summary ?? throw new ArgumentException("A run plays a case that has a case file.", nameof(playedCase));
        Acceleration = acceleration;
        Start = start;
        WaitTimeout = waitTimeout;
        SandboxVersion = sandboxVersion;
        CreatedAt = createdAt;
        Output = output ?? new RunOutput(null);
        Stopping = _stopping.Token;
    }

    /// <summary>Gets the run id.</summary>
    public string RunId { get; }

    /// <summary>Gets the key that binds the run.</summary>
    public Guid ApiKey { get; }

    /// <summary>Gets the case the run plays.</summary>
    public CaseEntry Case { get; }

    /// <summary>Gets the acceleration of the script clock.</summary>
    public double Acceleration { get; }

    /// <summary>Gets when the script clock starts, <see cref="RunStart"/>.</summary>
    public string Start { get; }

    /// <summary>Gets how long an <c>onConnect</c> run waits for a first connection, in real time.</summary>
    public TimeSpan WaitTimeout { get; }

    /// <summary>Gets the sandbox version the manifest names.</summary>
    public string SandboxVersion { get; }

    /// <summary>Gets the creation instant.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Gets the output of the run: the transcript, the timeline and the figures of the summary.</summary>
    public RunOutput Output { get; }

    /// <summary>Gets or sets the playback of the run; it never fails.</summary>
    public Task Playback { get; set; } = Task.CompletedTask;

    /// <summary>Gets the task that completes when the script clock starts.</summary>
    public Task Started => _started.Task;

    /// <summary>
    /// Gets the read of the run's script: it is known once the playback has begun, and the
    /// read itself completes, or fails, when the case file is parsed.
    /// </summary>
    public Task<Task<CaseScript>> Script => _script.Task;

    /// <summary>
    /// Gets or sets what the run has sent so far; null until the script clock has started and
    /// the script is read. It is read and set under the gate of the run's key only.
    /// </summary>
    public RunFeed? Feed { get; set; }

    /// <summary>Gets the token that is cancelled when the run is stopped; it can be read after the run is disposed.</summary>
    public CancellationToken Stopping { get; }

    /// <summary>Gets the status word.</summary>
    public string Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>Gets the instant the script clock started; null until it does.</summary>
    public DateTimeOffset? StartedAt
    {
        get
        {
            lock (_gate)
            {
                return _startedAt;
            }
        }
    }

    /// <summary>Gets a value indicating whether the run is <c>waiting</c> or <c>playing</c>.</summary>
    public bool IsLive => !RunStatus.IsTerminal(Status);

    /// <summary>Makes the read of the run's script known; the playback calls it as it begins.</summary>
    /// <param name="reading">The read.</param>
    public void AttachScript(Task<CaseScript> reading) => _script.TrySetResult(reading);

    /// <summary>Starts the script clock of a <c>waiting</c> run.</summary>
    /// <param name="at">The instant the clock starts at.</param>
    /// <returns>True when the run was waiting and now plays.</returns>
    public bool TryStart(DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_status != RunStatus.Waiting)
            {
                return false;
            }

            _status = RunStatus.Playing;
            _startedAt = at;
            Output.Started(at);
            Output.WriteManifest(ToManifest());
        }

        _started.TrySetResult();
        return true;
    }

    /// <summary>Ends a <c>playing</c> run as <c>completed</c>.</summary>
    /// <param name="at">The instant the last entry was sent.</param>
    /// <returns>True when the run was playing.</returns>
    public bool TryComplete(DateTimeOffset at) => TryFinish(RunStatus.Completed, null, at, RunStatus.Playing);

    /// <summary>Ends a live run as <c>failed</c>.</summary>
    /// <param name="at">The instant of the failure.</param>
    /// <param name="error">What stopped the sandbox from playing.</param>
    /// <returns>True when the run was live.</returns>
    public bool TryFail(DateTimeOffset at, string error) => TryFinish(RunStatus.Failed, error, at, null);

    /// <summary>Ends a live run as <c>stopped</c> and halts its playback.</summary>
    /// <param name="at">The instant of the stop.</param>
    /// <returns>True when the run was live.</returns>
    public bool TryStop(DateTimeOffset at)
    {
        lock (_gate)
        {
            if (!TryFinish(RunStatus.Stopped, null, at, null))
            {
                return false;
            }

            // The token is cancelled before the gate opens, so no reader sees the run stopped
            // with its playback still allowed to send. The callbacks run off this thread.
            _ = _stopping.CancelAsync();
            return true;
        }
    }

    /// <summary>Writes a directive that fires to the timeline of a <c>playing</c> run.</summary>
    /// <param name="directive">The directive entry.</param>
    /// <param name="at">The instant it fires.</param>
    /// <returns>True when the run plays and the directive is on its timeline.</returns>
    public bool TryRecordDirective(ScriptEntry directive, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(directive);
        lock (_gate)
        {
            if (_status != RunStatus.Playing)
            {
                return false;
            }

            _directives.Add((directive, at));
            Output.Directive(directive, at);
            return true;
        }
    }

    /// <summary>
    /// A <c>connectionHold</c> of the run fired: the hold is listed in the manifest, which is
    /// rewritten. The caller has written the directive to the timeline.
    /// </summary>
    /// <param name="directive">The directive entry.</param>
    /// <param name="at">The instant it fired.</param>
    /// <param name="closed">The channels on which the hold closed a connection.</param>
    public void Held(ScriptEntry directive, DateTimeOffset at, IEnumerable<string> closed)
    {
        ArgumentNullException.ThrowIfNull(directive);
        ArgumentNullException.ThrowIfNull(closed);
        lock (_gate)
        {
            if (RunStatus.IsTerminal(_status))
            {
                // The run was stopped between the timeline line of the directive and here.
                return;
            }

            _holds.Add(new ConnectionHold(directive.Index, directive.Channels, at, closed));
            Output.WriteManifest(ToManifest());
        }
    }

    /// <summary>
    /// A <c>connectionRelease</c> of the run fired: the channels it names are no longer held,
    /// a hold with no channel left has its release instant, and the manifest is rewritten.
    /// </summary>
    /// <param name="directive">The directive entry.</param>
    /// <param name="at">The instant it fired.</param>
    public void Released(ScriptEntry directive, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(directive);
        lock (_gate)
        {
            if (RunStatus.IsTerminal(_status))
            {
                return;
            }

            foreach (var hold in _holds)
            {
                hold.Release(directive.Channels, at);
            }

            Output.WriteManifest(ToManifest());
        }
    }

    /// <summary>
    /// The channels a release of the run waits on: those a hold closed a connection on, now
    /// released, with no connection back yet.
    /// </summary>
    /// <returns>The channels; empty when the script clock has nothing to wait for.</returns>
    public IReadOnlyList<string> AwaitedChannels()
    {
        lock (_gate)
        {
            return _holds.SelectMany(hold => hold.Awaited).Distinct(StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>
    /// The script clock stands still from an instant on, until <see cref="Returned"/> or
    /// <see cref="Runs"/>.
    /// </summary>
    /// <param name="since">The instant: the one the directive that stopped the clock was due at.</param>
    public void Stands(DateTimeOffset since)
    {
        lock (_gate)
        {
            _standsSince = since;
        }
    }

    /// <summary>
    /// An instant on the script clock: the time the clock stood still after the releases and
    /// in the recovery waits of the run is taken off it, and while the clock stands still it reads the instant it
    /// stopped at.
    /// </summary>
    /// <param name="now">The instant on the clock of the sandbox.</param>
    /// <returns>The instant the script clock reads.</returns>
    public DateTimeOffset OnScriptClock(DateTimeOffset now)
    {
        lock (_gate)
        {
            var reads = _standsSince is { } since && since < now ? since : now;
            return reads - _stood;
        }
    }

    /// <summary>
    /// A <c>recoveryWait</c> of the run fired: the wait is listed in the manifest, which is
    /// rewritten, and takes the earliest recovery request no wait has taken, if there is one.
    /// </summary>
    /// <param name="directive">The directive entry.</param>
    /// <param name="at">The instant it fired.</param>
    /// <param name="matchIds">The matches the state of the run holds.</param>
    public void WaitsForRecovery(ScriptEntry directive, DateTimeOffset at, IReadOnlyList<string> matchIds)
    {
        ArgumentNullException.ThrowIfNull(directive);
        lock (_gate)
        {
            if (RunStatus.IsTerminal(_status))
            {
                return;
            }

            var wait = new RecoveryWait(directive.Index, matchIds, at);
            _recoveryWaits.Add(wait);
            if (_recoveries.TryDequeue(out var requestedAt))
            {
                wait.Take(requestedAt);
            }

            Output.WriteManifest(ToManifest());
        }
    }

    /// <summary>
    /// A recovery request for a match of the run is served, its messages sent and on the
    /// output: the <c>recoveryWait</c> the run stands in takes it and the manifest is
    /// rewritten, or the next one to fire will.
    /// </summary>
    /// <param name="requestedAt">The instant of the request.</param>
    /// <returns>True when the request counts; false for a run that ended meanwhile.</returns>
    public bool RecoveryServed(DateTimeOffset requestedAt)
    {
        lock (_gate)
        {
            if (RunStatus.IsTerminal(_status))
            {
                return false;
            }

            if (_recoveryWaits.Find(wait => wait.RequestedAt is null) is { } open)
            {
                open.Take(requestedAt);
                Output.WriteManifest(ToManifest());
            }
            else
            {
                _recoveries.Enqueue(requestedAt);
            }

            return true;
        }
    }

    /// <summary>The <c>recoveryWait</c> the run stands in.</summary>
    /// <returns>The wait that has no recovery request yet; null when there is none.</returns>
    public RecoveryWait? OpenRecoveryWait()
    {
        lock (_gate)
        {
            return _recoveryWaits.Find(wait => wait.RequestedAt is null);
        }
    }

    /// <summary>The script clock runs again after <see cref="Stands"/>.</summary>
    /// <param name="at">The instant.</param>
    public void Runs(DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_standsSince is { } since)
            {
                _stood += at > since ? at - since : TimeSpan.Zero;
                _standsSince = null;
            }
        }
    }

    /// <summary>
    /// The connections a release waited on are back and the script clock runs again: every
    /// released hold has its return instant, and the manifest is rewritten.
    /// </summary>
    /// <param name="at">The instant.</param>
    public void Returned(DateTimeOffset at)
    {
        lock (_gate)
        {
            Runs(at);
            if (RunStatus.IsTerminal(_status))
            {
                return;
            }

            foreach (var hold in _holds)
            {
                hold.Return(at);
            }

            Output.WriteManifest(ToManifest());
        }
    }

    /// <summary>
    /// The manifest, <c>run.json</c> of <c>schemas/run-output/v1/run.schema.json</c>, with
    /// the figures of its <c>summary</c> as they stand.
    /// </summary>
    /// <returns>The manifest.</returns>
    public JsonObject ToManifest()
    {
        lock (_gate)
        {
            var playedCase = new JsonObject
            {
                ["caseId"] = Case.CaseId,
                ["version"] = _summary.Version,
                ["class"] = _summary.Class,
            };
            if (_summary.Sport is { } sport)
            {
                playedCase["sport"] = sport;
            }

            playedCase["tags"] = new JsonArray(_summary.Tags.Select(tag => (JsonNode?)tag).ToArray());
            playedCase["terminal"] = _summary.Terminal;

            return new JsonObject
            {
                ["outputVersion"] = SandboxApi.OutputVersion,
                ["runId"] = RunId,
                ["apiKey"] = ApiKey.ToString("D"),
                ["sandboxVersion"] = SandboxVersion,
                ["contract"] = _summary.ContractFetchedAt is { } fetchedAt
                    ? new JsonObject { ["fetchedAt"] = fetchedAt, ["newestChange"] = _summary.ContractNewestChange }
                    : null,
                ["case"] = playedCase,
                ["acceleration"] = Acceleration,
                ["start"] = Start,
                ["status"] = _status,
                ["error"] = _error,
                ["createdAt"] = Timestamp(CreatedAt),
                ["startedAt"] = _startedAt is { } startedAt ? Timestamp(startedAt) : null,
                ["finishedAt"] = _finishedAt is { } finishedAt ? Timestamp(finishedAt) : null,
                ["summary"] = Summary(),
                ["expected"] = new JsonArray(_summary.Expected.Select(id => (JsonNode?)id).ToArray()),
            };
        }
    }

    /// <summary>Writes <c>run.json</c> with the manifest as it stands; the registry calls it at creation.</summary>
    public void WriteManifest()
    {
        lock (_gate)
        {
            Output.WriteManifest(ToManifest());
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _stopping.Dispose();
                Output.Dispose();
            }
        }
    }

    private static string Timestamp(DateTimeOffset instant) => RunOutput.Timestamp(instant);

    /// <summary>
    /// The <c>summary</c> block: the figures the output keeps, the directives fired, in the
    /// order they fired, and the holds and the recovery waits, each in the same order, when the
    /// run fired one. The caller holds the gate of the run.
    /// </summary>
    private JsonObject Summary()
    {
        var summary = Output.Summary(new JsonArray(_directives.Select(fired => (JsonNode?)new JsonObject
        {
            ["scriptIndex"] = fired.directive.Index,
            ["directive"] = fired.directive.Directive,
            ["channels"] = new JsonArray(fired.directive.Channels.Select(channel => (JsonNode?)channel).ToArray()),
            ["at"] = Timestamp(fired.at),
        }).ToArray()));
        if (_holds.Count > 0)
        {
            summary["connectionHolds"] = new JsonArray(_holds.Select(hold => (JsonNode?)new JsonObject
            {
                ["scriptIndex"] = hold.ScriptIndex,
                ["channels"] = new JsonArray(hold.Channels.Select(channel => (JsonNode?)channel).ToArray()),
                ["heldAt"] = Timestamp(hold.HeldAt),
                ["releasedAt"] = hold.ReleasedAt is { } releasedAt ? Timestamp(releasedAt) : null,
                ["returnedAt"] = hold.ReturnedAt is { } returnedAt ? Timestamp(returnedAt) : null,
            }).ToArray());
        }

        if (_recoveryWaits.Count > 0)
        {
            summary["recoveryWaits"] = new JsonArray(_recoveryWaits.Select(wait => (JsonNode?)new JsonObject
            {
                ["scriptIndex"] = wait.ScriptIndex,
                ["matchIds"] = new JsonArray(wait.MatchIds.Select(id => (JsonNode?)id).ToArray()),
                ["waitingAt"] = Timestamp(wait.WaitingAt),
                ["requestedAt"] = wait.RequestedAt is { } requestedAt ? Timestamp(requestedAt) : null,
            }).ToArray());
        }

        return summary;
    }

    private bool TryFinish(string status, string? error, DateTimeOffset at, string? from)
    {
        lock (_gate)
        {
            if (RunStatus.IsTerminal(_status) || (from is not null && _status != from))
            {
                return false;
            }

            _status = status;
            _error = error;
            _finishedAt = at;

            // Under the gate: a reader that finds the run terminal finds its output final.
            Output.Finished(status, at);
            Output.WriteManifest(ToManifest(), last: true);
            return true;
        }
    }
}
