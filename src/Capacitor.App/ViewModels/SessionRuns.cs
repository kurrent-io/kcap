using System.Globalization;
using Avalonia.Collections;
using Capacitor.Cli.Core;

namespace Capacitor.App.ViewModels;

/// The subagents and background commands of one session, folded from each projected line's signals and tool results.
/// Owned by the workspace and shared by the chat tab and the work-context pane; every call is
/// made on the UI thread. The rows rebuild from the log on a feed reset, so nothing here is
/// persisted.
public sealed class SessionRuns(TimeProvider time) {
    readonly AvaloniaList<RunRow> _rows = new();
    readonly AvaloniaList<RunRow> _running = new();
    readonly AvaloniaList<RunRow> _agents = new();
    readonly AvaloniaList<RunRow> _runningAgents = new();
    readonly Dictionary<string, RunRow> _byCall = new(StringComparer.Ordinal);
    /// Calls that may still go to the background, by call id; a Detached promotes one to a row,
    /// its result drops it. The session's end leaves them: a remote lane can turn it back off.
    readonly Dictionary<string, RunSignal.Started> _pending = new(StringComparer.Ordinal);
    /// The row an agent id currently belongs to; the latest Detached wins.
    readonly Dictionary<string, RunRow> _byAgent = new(StringComparer.Ordinal);
    /// Agents the transcript reports on itself. A stop names no run and a Claude agent stops at every
    /// pause, so stops count only while the stream carries no report for their agent.
    readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    /// Ids that arrived before the row they name: by call when the source knew it, otherwise in arrival
    /// order. The local meta file and the server's start record can both beat the call's own line.
    readonly Dictionary<string, string> _earlyByCall = new(StringComparer.Ordinal);
    readonly List<string> _earlyUnpaired = [];
    /// Within one projection, the unnamed running rows as they stood when an id was first held.
    List<RunRow>? _candidates;
    const int MaxEarly = 16;
    /// Rows per presented state, indexed by the state's value.
    readonly int[] _counts = new int[Enum.GetValues<RunState>().Length];
    int _runningBackground;
    /// The latest restart heard, for a line that lands behind it.
    DateTimeOffset? _restartedAt;
    /// The latest reopen heard, for a wait that lands behind it.
    DateTimeOffset? _reopenedAt;
    bool _sessionOver;
    bool _opensSubagents = true;
    /// What has been folded, cut down to what folding reads, while KeepsHistory is set.
    List<ChatProjectionResult>? _history;

    public IAvaloniaReadOnlyList<RunRow> Rows => _rows;
    /// The rows of Rows that present as running, in arrival order.
    public IAvaloniaReadOnlyList<RunRow> Running => _running;
    public int RunningCount => Count(RunState.Running);
    public int RunningCommandCount => _running.Count(row => row.IsShell);
    public RunningWork Work => new(RunningCommandCount, _runningAgents.Count);
    /// The subagent rows, which the sidebar lists; commands are listed only above the composer.
    public IAvaloniaReadOnlyList<RunRow> Agents => _agents;
    public IAvaloniaReadOnlyList<RunRow> RunningAgents => _runningAgents;

    public int Count(RunState state) => _counts[(int)state];

    /// Set once the owner has folded the transcript it read; until then an empty set of rows says
    /// nothing about what the session is running.
    public bool Seeded { get; private set; }

    public void MarkSeeded() {
        if (Seeded) return;
        Seeded = true;
        Changed?.Invoke();
    }

    /// Raised after any call that changed how many rows present any one state, or how many running
    /// rows are in the background.
    public event Action? Changed;

    /// The lane's verdict that nothing more will arrive: a view over the rows, not a transition,
    /// so a remote row coming back turns it off and its running rows read as running again.
    public bool SessionOver {
        get => _sessionOver;
        set {
            if (_sessionOver == value) return;
            _sessionOver = value;
            Refresh();
        }
    }

    /// Whether this lane can open a subagent's own transcript; a row offers to open only when it can.
    public bool OpensSubagents {
        get => _opensSubagents;
        set {
            if (_opensSubagents == value) return;
            _opensSubagents = value;
            foreach (var row in _rows) row.Openable = value;
        }
    }

    public void Apply(ChatProjectionResult projection) => ApplyAll([projection]);

    /// Keeps what has been folded, so lines from before it can still be folded ahead of it.
    public bool KeepsHistory {
        get => _history is not null;
        set => _history = value ? _history ?? [] : null;
    }

    /// Folds lines from before everything applied so far: the rows rebuild from those lines and the
    /// kept history, in stream order. Without KeepsHistory there is nothing to fold them ahead of.
    public void Prepend(IEnumerable<ChatProjectionResult> earlier) {
        if (_history is not { } history) return;
        var reduced = earlier.Select(Reduce).OfType<ChatProjectionResult>().ToList();
        if (reduced.Count == 0) return;
        var log = reduced.Concat(history).ToList();
        Reset();
        foreach (var projection in log) Fold(projection);
        _history = log;
        // The rows are new objects even when their counts are not, and a listener holding the old ones must re-read.
        if (!Refresh()) Changed?.Invoke();
    }

    /// The run signals and tool-result keys: the only parts Fold reads.
    static ChatProjectionResult? Reduce(ChatProjectionResult projection) {
        var results = projection.Envelopes
            .Where(static e => e is { Kind: AcpEventKind.ToolResult, ToolCallId: not null })
            .Select(static e => new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolCallId: e.ToolCallId, ToolIsError: e.ToolIsError, TimestampIso: e.TimestampIso))
            .ToArray();
        return results.Length == 0 && projection.Runs.Count == 0 ? null : new(results, [], projection.Runs);
    }

    /// One refresh per batch: a replayed command that started and finished inside it must never
    /// surface as running, or every surface counting commands flickers when a session opens.
    public void ApplyAll(IEnumerable<ChatProjectionResult> projections) {
        foreach (var projection in projections) {
            Fold(projection);
            if (_history is not null && Reduce(projection) is { } kept) _history.Add(kept);
        }
        Refresh();
    }

    void Fold(ChatProjectionResult projection) {
        HashSet<string>? detachedHere = null;
        _candidates = _earlyUnpaired.Count == 0 ? null : UnnamedRunning().ToList();
        foreach (var signal in projection.Runs) {
            switch (signal) {
                case RunSignal.Started started:
                    Start(started);
                    break;
                case RunSignal.Detached detached:
                    (detachedHere ??= new(StringComparer.Ordinal)).Add(detached.CallId);
                    Detach(detached);
                    break;
                case RunSignal.Resumed resumed:
                    (detachedHere ??= new(StringComparer.Ordinal)).Add(resumed.CallId);
                    Resume(resumed);
                    break;
                case RunSignal.Waiting waiting:
                    if (Report(RowFor(waiting.CallId, waiting.AgentId, waiting.At), waiting.AgentId) is not { } paused) break;
                    paused.Waited(waiting.At);
                    if (waiting.At < _reopenedAt) paused.CutOff(_reopenedAt.Value);
                    break;
                case RunSignal.Stopped stopped:
                    if (!_reported.Contains(stopped.AgentId)) SoleRun(stopped)?.Stop(stopped.At);
                    DropHeldIfACandidateEnded();
                    break;
                case RunSignal.Finished finished:
                    Finish(finished);
                    DropHeldIfACandidateEnded();
                    break;
                case RunSignal.Restarted restarted:
                    if (!(_restartedAt > restarted.At)) _restartedAt = restarted.At;
                    // The server hears a resume from a hook, which can land after the new process's own lines.
                    foreach (var row in _rows.Where(r => r.StartedAt < restarted.At)) row.CutOff(restarted.At);
                    DropHeldIfACandidateEnded();
                    break;
                case RunSignal.Reopened reopened:
                    if (!(_reopenedAt > reopened.At)) _reopenedAt = reopened.At;
                    foreach (var row in _rows.Where(r => r.WaitedAt < reopened.At)) row.CutOff(reopened.At);
                    DropHeldIfACandidateEnded();
                    break;
                case RunSignal.Identified identified:
                    Identify(identified);
                    break;
            }
        }
        foreach (var envelope in projection.Envelopes) {
            if (envelope.Kind != AcpEventKind.ToolResult || envelope.ToolCallId is not { } callId) continue;
            // The launch acknowledgement arrives beside its Detached or Resumed and must not end the
            // row; a later result for the same call, an error included, does.
            if (detachedHere?.Contains(callId) == true) continue;
            _pending.Remove(callId);
            if (_byCall.TryGetValue(callId, out var row))
                row.End(envelope.ToolIsError ? RunState.Failed : RunState.Done, Stamp(envelope.TimestampIso));
            DropHeldIfACandidateEnded();
        }
        _candidates = null;
    }

    public void Clear() {
        _history?.Clear();
        Reset();
        Refresh();
    }

    /// Forgets every row without publishing the empty state, for a caller that folds again at once.
    void Reset() {
        _rows.Clear();
        _byCall.Clear();
        _byAgent.Clear();
        _reported.Clear();
        _pending.Clear();
        _earlyByCall.Clear();
        _earlyUnpaired.Clear();
        _restartedAt = null;
        _reopenedAt = null;
    }

    /// Re-reads the clock for the running rows' elapsed time.
    public void Tick() => Refresh();

    void Start(RunSignal.Started started) {
        if (_byCall.ContainsKey(started.CallId)) return;
        if (started.Provisional) {
            _pending[started.CallId] = started;
            return;
        }
        Add(started);
    }

    RunRow Add(RunSignal.Started started) {
        var row = new RunRow(started.CallId, started.Name, started.Description, started.At, started.Kind) { Openable = _opensSubagents };
        Place(row);
        if (row.Kind == RunKind.Agent) {
            if (_earlyByCall.Remove(started.CallId, out var agentId)) Name(row, agentId);
            else PairUnpaired();
        }
        return row;
    }

    /// A pre-restart line can land behind the restart on the server's stream, and reads as if it had not.
    void Place(RunRow row) {
        _byCall[row.CallId] = row;
        _rows.Add(row);
        if (row.StartedAt < _restartedAt) row.CutOff(_restartedAt.Value);
    }

    void Detach(RunSignal.Detached detached) {
        if (!_byCall.TryGetValue(detached.CallId, out var row)) {
            if (!_pending.Remove(detached.CallId, out var pending)) return;
            row = Add(pending);
        }
        if (row is { IsEnded: true, IsCutOff: false }) return;
        row.MarkBackground();
        Name(row, detached.AgentId);
        PairUnpaired();
    }

    /// A second run of a subagent takes the first run's name and the agent id. The resume says the last
    /// run stopped, but that run's notification can land after it, so a row still running ends without
    /// the outcome that notification then supplies.
    void Resume(RunSignal.Resumed resumed) {
        if (_byCall.ContainsKey(resumed.CallId) || !_byAgent.TryGetValue(resumed.AgentId, out var previous)) return;
        previous.End(null, resumed.At);
        var row = new RunRow(resumed.CallId, previous.Name, previous.Description, resumed.At, previous.Kind) { Openable = _opensSubagents };
        Place(row);
        row.MarkBackground();
        Name(row, resumed.AgentId);
    }

    /// Names the subagent a call started, from a source that reads it outside the projected lines.
    public void Identify(string callId, string agentId) {
        var identified = new RunSignal.Identified(callId, agentId);
        Identify(identified);
        _history?.Add(new([], [], [identified]));
    }

    /// An id with no call names a subagent only when one running subagent is still unnamed: parallel calls
    /// and their start records arrive in no fixed order, so with two candidates either could be the one.
    void Identify(RunSignal.Identified identified) {
        if (identified.CallId is { } callId) {
            if (_byCall.TryGetValue(callId, out var row)) {
                // A launch already named by its id must not take the agent back from a later run of it.
                if (row.Kind == RunKind.Agent && row.AgentId != identified.AgentId) Name(row, identified.AgentId);
                PairUnpaired();
            } else if (_earlyByCall.Count < MaxEarly) {
                _earlyByCall[callId] = identified.AgentId;
            }
            return;
        }
        // An agent already placed by its own call stays there: a guess never moves it.
        if (_byAgent.ContainsKey(identified.AgentId) || _rows.Any(r => r.AgentId == identified.AgentId)) return;
        if (!_earlyUnpaired.Contains(identified.AgentId)) {
            if (_earlyUnpaired.Count == 0) _candidates = UnnamedRunning().ToList();
            if (_earlyUnpaired.Count == MaxEarly) _earlyUnpaired.RemoveAt(0);
            _earlyUnpaired.Add(identified.AgentId);
        }
        PairUnpaired();
    }

    /// One nameless id meets one running unnamed subagent: with more of either, the order says nothing.
    void PairUnpaired() {
        if (_earlyUnpaired.Count != 1) return;
        var unnamed = UnnamedRunning().Take(2).ToList();
        if (unnamed.Count == 1) Name(unnamed[0], _earlyUnpaired[0]);
    }

    // A candidate that ends could have been the held ids' own, so they can no longer be placed on whoever is left —
    // dropped at once, before a later signal in the same projection pairs them.
    void DropHeldIfACandidateEnded() {
        if (_candidates?.Any(row => row.IsEnded) == true) _earlyUnpaired.Clear();
    }

    IEnumerable<RunRow> UnnamedRunning() =>
        _rows.Where(r => r is { Kind: RunKind.Agent, AgentId: null, IsEnded: false, IsBackground: false });

    /// The call's own id outranks an earlier guess, and the agent's end then finds this row.
    void Name(RunRow row, string agentId) {
        if (row.AgentId is { } previous && previous != agentId
            && _byAgent.TryGetValue(previous, out var held) && ReferenceEquals(held, row))
            _byAgent.Remove(previous);
        row.Identify(agentId);
        _byAgent[agentId] = row;
        _earlyUnpaired.Remove(agentId);
    }

    void Finish(RunSignal.Finished finished) {
        var outcome = finished.Outcome switch {
            null                    => (RunState?)null,
            RunOutcome.Failed  => RunState.Failed,
            RunOutcome.Stopped => RunState.Stopped,
            _                       => RunState.Done,
        };
        Report(RowFor(finished.CallId, finished.AgentId, finished.At), finished.AgentId)?.End(outcome, finished.At);
    }

    RunRow? Report(RunRow? row, string? agentId) {
        if (agentId is not null) _reported.Add(agentId);
        if (row?.AgentId is { } named) _reported.Add(named);
        return row;
    }

    /// A stop names no run, is dated when the server heard it, and comes at each pause as well as at the
    /// end, so it counts only while its agent has a single run. A resumed agent's later runs then end
    /// only on the transcript's report, at a restart, or with the session.
    RunRow? SoleRun(RunSignal.Stopped stopped) {
        RunRow? sole = null;
        foreach (var row in _rows) {
            if (row.AgentId != stopped.AgentId) continue;
            if (sole is not null) return null;
            sole = row;
        }
        return sole?.StartedAt <= stopped.At ? sole : null;
    }

    /// A known call id decides alone and never falls through to the agent id: a repeated
    /// notification for a first execution must not reach a second one holding the same id. By
    /// agent id, a signal goes to the run that was live at its time: a run's notification can land
    /// after the next run started.
    RunRow? RowFor(string? callId, string? agentId, DateTimeOffset at) {
        if (callId is not null && _byCall.TryGetValue(callId, out var byCall)) return byCall;
        if (agentId is null || !_byAgent.TryGetValue(agentId, out var owner)) return null;
        return at >= owner.StartedAt ? owner : _rows.LastOrDefault(r => r.AgentId == agentId && r.StartedAt <= at);
    }

    DateTimeOffset Stamp(string? iso) =>
        iso is not null && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at : time.GetUtcNow();

    /// True when it raised Changed.
    bool Refresh() {
        var now = time.GetUtcNow();
        Span<int> counts = stackalloc int[_counts.Length];
        foreach (var row in _rows) {
            row.Present(_sessionOver, now);
            counts[(int)row.State]++;
        }
        StableRows.Sync(_running, _rows.Where(row => row.IsRunning));
        StableRows.Sync(_agents, _rows.Where(row => !row.IsShell));
        StableRows.Sync(_runningAgents, _running.Where(row => !row.IsShell));
        var runningBackground = _running.Count(row => row.IsBackground);
        if (counts.SequenceEqual(_counts) && runningBackground == _runningBackground) return false;
        counts.CopyTo(_counts);
        _runningBackground = runningBackground;
        Changed?.Invoke();
        return true;
    }
}
