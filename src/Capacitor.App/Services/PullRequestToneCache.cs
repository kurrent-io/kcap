using System.Collections.Frozen;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.PullRequests;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.App.Services;

/// The PR tone of every listed session, keyed by session id. A row whose listing carried its PR
/// links is marked from the row, and only the PRs it lists without a state are read here; any other
/// row the rail shows is read on a slow cadence through the same links-then-overview path the open
/// workspace uses. A session without a tone is absent rather than mapped to None, so consumers can
/// test membership.
///
/// A read's titles show only within its access window; past it the summary keeps each PR's number
/// and lifecycle, which the tone already reveals. Renewing the window instead would re-read every
/// shown session every twenty seconds, and with the gh reader each read is a process spawn.
public sealed class PullRequestToneCache : IDisposable {
    static readonly TimeSpan DefaultRefreshEvery = TimeSpan.FromMinutes(2);
    static readonly TimeSpan DefaultEndedRefreshEvery = TimeSpan.FromMinutes(10);
    static readonly TimeSpan MinimumHold = TimeSpan.FromSeconds(1);
    /// A deadline already past still waits this long, so rounding cannot spin the timer.
    static readonly TimeSpan MinimumWake = TimeSpan.FromMilliseconds(10);
    /// The longest delay a system timer accepts is just under 2^32 ms; a server's retry time can lie beyond it.
    static readonly TimeSpan MaximumWake = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    /// Every listed session comes due at once after a connect or a scope switch, and the server
    /// refuses a fifth concurrent PR read from one user.
    const int MaxConcurrentReads = 4;

    /// What the cache holds for one listed session. The version is reissued on every invalidation, so
    /// a read started before it recognises its result as stale.
    sealed class Entry(long version) {
        public long                    Version = version;
        public PullRequestTone?        Tone;
        public RailPullRequestSummary? Summary;
        /// When the summary's reads were taken and how many seconds of access they carried; null
        /// once its titles are dropped.
        public (long Started, double Seconds)? Access;
        public long?                   ReadAt;
        /// Every PR the last read revealed is merged or closed.
        public bool                    Settled;
        /// The PRs the session's row lists, or null when its row carried no listing.
        public IReadOnlyList<ListedItem>? Listed;
        /// The listed PRs the server has no state for and a reader could supply one.
        public IReadOnlyList<PullRequestSubjectDto> Missing = [];
        /// States read here for <see cref="Missing"/> PRs, as the listing words them.
        public readonly Dictionary<PullRequestSubjectDto, string> Filled = [];

        /// A merge is final; every other state a listing left out can still change.
        public bool IsUnresolved(PullRequestSubjectDto subject) => Filled.GetValueOrDefault(subject) != "merged";

        /// States a pull request card read, each with the state the listing gave at the time. The server's record
        /// trails GitHub by minutes, so the card's stands until the listing says something else.
        public readonly Dictionary<PullRequestSubjectDto, (string State, string? ListedAs)> Observed = [];

        public string? StateOf(ListedItem item) =>
            item.State != "merged" && Observed.TryGetValue(item.Subject, out var seen) ? seen.State
            : HasState(item) ? item.State : Filled.GetValueOrDefault(item.Subject);

        public void DropSummary() {
            Summary = null;
            Access  = null;
        }
    }

    sealed record ListedItem(PullRequestSubjectDto Subject, string? Title, string? State);

    static bool HasState(ListedItem item) => ListedTone(item.State) != PullRequestTone.None;

    readonly IPullRequestSource _source;
    readonly TimeProvider _time;
    readonly TimeSpan _refreshEvery;
    readonly TimeSpan _endedRefreshEvery;
    readonly object _lock = new();
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    /// Outlives a removed entry: a session listed again waits for the read it still has in flight.
    readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    long _nextVersion;
    readonly BehaviorSubject<IReadOnlyDictionary<string, PullRequestTone>> _published = new(FrozenDictionary<string, PullRequestTone>.Empty);
    readonly BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>> _summaryPublished = new(FrozenDictionary<string, RailPullRequestSummary>.Empty);
    readonly CompositeDisposable _subscriptions = new();
    readonly CancellationTokenSource _cancel = new();
    readonly ITimer _timer;
    /// The sessions read here. A listed one among them is due only while its listing lacks a state.
    IReadOnlySet<string> _sessions = FrozenSet<string>.Empty;
    /// Those plus the ones the rail hides, whose entries are kept so a row shown again keeps its
    /// chip and its cadence.
    IReadOnlySet<string> _kept = FrozenSet<string>.Empty;
    /// Sessions marked from the PR links their listing row carried.
    IReadOnlyDictionary<string, RepoSessionPullRequests> _listed = FrozenDictionary<string, RepoSessionPullRequests>.Empty;
    /// Sessions no daemon here hosts — ended, a terminal's, a teammate's: none is this app's to poll
    /// every two minutes, and under Team there can be hundreds.
    IReadOnlySet<string> _slowSessions = FrozenSet<string>.Empty;
    /// Ended sessions: once their PRs have all settled, nothing but a workspace refresh reads them again.
    IReadOnlySet<string> _endedSessions = FrozenSet<string>.Empty;
    /// The server's read budget is the user's, not a session's: once it refuses one read, no read
    /// starts before the time it gave.
    DateTime _heldUntil = DateTime.MinValue;
    bool _disposed;

    public PullRequestToneCache(
            IAgentDirectory directory, IPullRequestSource source, TimeProvider time,
            IObservable<Func<AgentRow, bool>>? shown = null,
            TimeSpan? refreshEvery = null, TimeSpan? endedRefreshEvery = null) {
        _source = source;
        _time = time;
        _refreshEvery = refreshEvery ?? DefaultRefreshEvery;
        _endedRefreshEvery = endedRefreshEvery ?? DefaultEndedRefreshEvery;
        // Created before the subscription, whose first emission drains and arms it.
        _timer = time.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        directory.Rows.Connect().ToCollection()
            .CombineLatest(directory.LocalDaemonOnAppServer, shown ?? Observable.Return<Func<AgentRow, bool>>(_ => true),
                (rows, localOnAppServer, isShown) => (
                Listed: rows.Where(r => r is { SessionId.Length: > 0, ListedPullRequests: not null })
                    .GroupBy(r => r.SessionId!, StringComparer.Ordinal)
                    .ToFrozenDictionary(g => g.Key, g => g.First().ListedPullRequests!, StringComparer.Ordinal),
                Polled: rows.Where(r => r.SessionId is { Length: > 0 } && Polled(r, localOnAppServer)).ToList(),
                IsShown: isShown))
            .Subscribe(next => {
                var rows = next.Polled.Where(next.IsShown).ToList();
                lock (_lock) {
                    _listed = next.Listed;
                    MarkListed();
                    _kept = next.Polled.Select(r => r.SessionId!).ToFrozenSet(StringComparer.Ordinal);
                    _sessions = rows.Select(r => r.SessionId!).ToFrozenSet(StringComparer.Ordinal);
                    _slowSessions = rows.Where(r => r.Origin == AgentOrigin.Server).Select(r => r.SessionId!)
                        .Except(rows.Where(r => r.Origin != AgentOrigin.Server).Select(r => r.SessionId!))
                        .ToFrozenSet(StringComparer.Ordinal);
                    _endedSessions = rows.Where(r => r.IsEndedSession).Select(r => r.SessionId!)
                        .Except(rows.Where(r => !r.IsEndedSession).Select(r => r.SessionId!))
                        .ToFrozenSet(StringComparer.Ordinal);
                }
                Tick();
            })
            .DisposeWith(_subscriptions);
    }

    /// A teammate's session is never read here, whichever lane shows it: each read costs the server
    /// a visibility check and a GitHub-backed admission per PR every access window, and under Team
    /// there are hundreds. Its PRs show when it opens. A daemon row the server has not named yet is
    /// presumed the viewer's own, as the directory presumes; a listed row waits for the owners read.
    /// A local row's session id names a session on whatever server the daemon reports; only while
    /// that is the app's own server can it be read here (the directory's own rule).
    static bool Polled(AgentRow row, bool localOnAppServer) => row.Origin switch {
        AgentOrigin.Local => localOnAppServer && row.OwnerIsViewer != false,
        AgentOrigin.Server => row.OwnerIsViewer == true,
        _ => row.OwnerIsViewer != false,
    };

    /// The rail's filter while the main window is shown, and no row while it is not: only the main window shows
    /// these tones, so a window hidden to the tray reads nothing, and a row that came due while it was hidden is
    /// read as soon as it shows again.
    public static IObservable<Func<AgentRow, bool>> RowsShownWhile(IObservable<bool> windowShown, IObservable<Func<AgentRow, bool>> rail) =>
        rail.CombineLatest(windowShown.DistinctUntilChanged(), (shown, visible) => visible ? shown : _ => false);

    public IObservable<IReadOnlyDictionary<string, PullRequestTone>> Tones => _published.DistinctUntilChanged(new MapEquality());

    public IReadOnlyDictionary<string, PullRequestTone> Current => _published.Value;

    public IObservable<IReadOnlyDictionary<string, RailPullRequestSummary>> Summaries => _summaryPublished;
    public IReadOnlyDictionary<string, RailPullRequestSummary> CurrentSummaries => _summaryPublished.Value;

    /// A workspace discovered new links; recheck this session without waiting for the background poll.
    public void Refresh(string session) {
        lock (_lock) {
            if (_disposed || !_sessions.Contains(session)) return;
            // An older in-flight list must not publish after the workspace's newer discovery.
            var entry = EntryFor(session);
            entry.Version = ++_nextVersion;
            entry.ReadAt  = null;
        }
        Tick();
    }

    /// A pull request card read this PR. Every row listing it shows that state at once, without a read of its own.
    public void Observe(PullRequestSubjectDto subject, PullRequestOverviewDto overview) {
        var state = StateOf(overview);
        if (ListedTone(state) == PullRequestTone.None) return;
        lock (_lock) {
            if (_disposed) return;
            var changed = false;
            foreach (var entry in _entries.Values) {
                if (entry.Listed is not { } listed || listed.FirstOrDefault(pr => pr.Subject == subject) is not { } item) continue;
                // A merge is final, so a read that began before it and lands after cannot undo it.
                if (entry.StateOf(item) == "merged") continue;
                entry.Observed[subject] = (state!, item.State);
                changed |= Mark(entry, listed);
            }
            if (!changed) return;
            Publish();
            PublishSummaries();
        }
    }

    Entry EntryFor(string session) {
        if (!_entries.TryGetValue(session, out var entry)) _entries[session] = entry = new Entry(++_nextVersion);

        return entry;
    }

    TimeSpan CadenceFor(string session) => _slowSessions.Contains(session) ? _endedRefreshEvery : _refreshEvery;

    /// Under the lock. A listed session whose every PR has a final or a listed state has nothing to read.
    static bool NothingToRead(Entry entry) => entry.Listed is not null && !entry.Missing.Any(entry.IsUnresolved);

    bool Due(string session, Entry entry, long stamp) => !NothingToRead(entry) && (entry.ReadAt is not { } at
        || (!(entry.Settled && _endedSessions.Contains(session)) && _time.GetElapsedTime(at, stamp) >= CadenceFor(session)));

    /// The entry a read started at <paramref name="version"/> may still write to, or null when that read is stale.
    Entry? LiveEntry(string session, long version) =>
        !_disposed && _entries.TryGetValue(session, out var entry) && entry.Version == version ? entry : null;

    const int Idle = 0, Draining = 1, DrainAgain = 2;
    int _drainState;

    /// One drain at a time, iterative: a read that finishes without awaiting calls back in from its
    /// own stack, and a nested drain per due session would grow with the listing. A caller that
    /// finds a drain running asks it for one more pass. The request and the drain's exit are one
    /// state, changed only by compare-and-swap, so a request made as the drain exits is never lost:
    /// nothing else would wake the cache before its next deadline.
    void Tick() {
        while (true) {
            var state = Volatile.Read(ref _drainState);
            if (state == DrainAgain) return;
            if (state == Draining) {
                if (Interlocked.CompareExchange(ref _drainState, DrainAgain, Draining) == Draining) return;
                continue;
            }
            if (Interlocked.CompareExchange(ref _drainState, Draining, Idle) == Idle) break;
        }
        try {
            while (true) {
                Drain();
                if (Interlocked.CompareExchange(ref _drainState, Idle, Draining) == Draining) return;
                // Only this drain moves the state off DrainAgain.
                Volatile.Write(ref _drainState, Draining);
            }
        } catch {
            Volatile.Write(ref _drainState, Idle);
            throw;
        }
    }

    void Drain() {
        List<(string Session, long Version)> due;
        CancellationToken ct;
        lock (_lock) {
            if (_disposed) return;
            // One reading of each clock for the whole pass: what was not due when the reads were
            // picked must be what the timer is armed for.
            var now = _time.GetUtcNow().UtcDateTime;
            var stamp = _time.GetTimestamp();
            // Taken under the lock: a dispose racing the reads below would otherwise hand them a disposed source.
            ct = _cancel.Token;
            var tonesChanged = false;
            var summariesChanged = false;
            foreach (var session in _entries.Keys.Where(s => !_kept.Contains(s) && !_listed.ContainsKey(s)).ToList()) {
                var gone = _entries[session];
                tonesChanged     |= gone.Tone is not null;
                summariesChanged |= gone.Summary is not null;
                _entries.Remove(session);
            }
            foreach (var session in _sessions) EntryFor(session);
            foreach (var entry in _entries.Values.Where(e => e.Access is { } access
                         && _time.GetElapsedTime(access.Started, stamp).TotalSeconds >= access.Seconds - 5)) {
                entry.Access = null;
                entry.Summary = entry.Summary is { } summary
                    ? new(summary.MenuItems.Select(item => item with { Title = null }).ToArray()) : null;
                summariesChanged = true;
            }
            if (tonesChanged) Publish();
            if (summariesChanged) PublishSummaries();
            due = now < _heldUntil ? [] : _sessions
                .Select(s => (Session: s, Entry: _entries[s]))
                .Where(e => !_inFlight.Contains(e.Session) && Due(e.Session, e.Entry, stamp))
                .Take(Math.Max(0, MaxConcurrentReads - _inFlight.Count))
                .Select(e => (e.Session, e.Entry.Version)).ToList();
            foreach (var (session, _) in due) {
                _inFlight.Add(session);
                _entries[session].ReadAt = stamp;
            }
            ScheduleNext(now, stamp);
        }
        foreach (var (session, version) in due) _ = ReadAsync(session, version, ct);
    }

    /// Under the lock. Arms the timer for the earliest moment a drain could find work: a session's
    /// next read, a summary's titles dropping, or the end of a hold. A session due now but held back
    /// for a slot needs no wake: the read that frees the slot drains again.
    void ScheduleNext(DateTime now, long stamp) {
        TimeSpan? next = null;
        void Consider(TimeSpan at) { if (next is not { } current || at < current) next = at; }
        foreach (var entry in _entries.Values) {
            if (entry.Access is { } access)
                Consider(TimeSpan.FromSeconds(access.Seconds - 5) - _time.GetElapsedTime(access.Started, stamp));
        }
        if (now < _heldUntil) Consider(_heldUntil - now);
        else
            foreach (var session in _sessions) {
                var entry = _entries[session];
                if (_inFlight.Contains(session) || NothingToRead(entry) || entry.ReadAt is not { } at || entry.Settled && _endedSessions.Contains(session)) continue;
                var remaining = CadenceFor(session) - _time.GetElapsedTime(at, stamp);
                if (remaining > TimeSpan.Zero) Consider(remaining);
            }
        // A wake past the far deadline only drains early and re-arms; the hold itself stands.
        var wait = next is not { } delay ? Timeout.InfiniteTimeSpan
            : delay < MinimumWake ? MinimumWake
            : delay > MaximumWake ? MaximumWake : delay;
        _timer.Change(wait, Timeout.InfiniteTimeSpan);
    }

    /// Under the lock. Rows re-emit whenever any session changes, so only a session becoming listed
    /// or ceasing to be invalidates its read in flight: a listed session's read fills in one PR at a
    /// time and stays good whatever else the listing says.
    void MarkListed() {
        var changed = false;
        foreach (var (session, entry) in _entries) {
            if (entry.Listed is null || _listed.ContainsKey(session)) continue;
            entry.Version = ++_nextVersion;
            entry.Listed  = null;
            entry.Missing = [];
            entry.Filled.Clear();
            entry.Observed.Clear();
            entry.ReadAt  = null;
            entry.Settled = false;
        }
        var seen = _entries.Values.SelectMany(e => e.Observed).ToLookup(o => o.Key, o => o.Value);
        foreach (var (session, listed) in _listed) {
            var entry = EntryFor(session);
            var before = entry.Listed ?? [];
            if (entry.Listed is null) {
                entry.Version = ++_nextVersion;
                entry.Settled = false;
            }
            entry.Listed = (listed.Items ?? [])
                .Select(pr => new ListedItem(ListedPullRequest.Subject(pr), pr.Title, pr.State))
                .Where(item => PullRequestWire.ValidSubject(item.Subject))
                .DistinctBy(item => item.Subject).ToList();
            var missing = entry.Listed.Where(item => !HasState(item) && item.Subject.Provider != "unknown")
                .Select(item => item.Subject).ToList();
            if (missing.Except(entry.Missing).Any()) {
                entry.ReadAt  = null;
                entry.Settled = false;
            }
            entry.Missing = missing;
            foreach (var subject in entry.Filled.Keys.Except(missing).ToList())
                if (entry.IsUnresolved(subject) || entry.Listed.All(item => item.Subject != subject)) entry.Filled.Remove(subject);
            // A PR new to this row takes what a card read while another row listed it.
            foreach (var item in entry.Listed.ExceptBy(before.Select(pr => pr.Subject), pr => pr.Subject)) {
                var held = seen[item.Subject].FirstOrDefault(state => StillHolds(state, item));
                if (held.State is not null) entry.Observed[item.Subject] = held;
            }
            foreach (var (subject, state) in entry.Observed.ToList()) {
                if (entry.Listed.FirstOrDefault(pr => pr.Subject == subject) is not { } item || !StillHolds(state, item))
                    entry.Observed.Remove(subject);
            }
            changed |= Mark(entry, entry.Listed);
        }
        if (!changed) return;
        Publish();
        PublishSummaries();
    }

    /// A merge is final; any other state a card read stands only while the listing says what it said then.
    static bool StillHolds((string State, string? ListedAs) seen, ListedItem item) =>
        seen.State == "merged" || seen.ListedAs == item.State;

    /// Under the lock. Whether the entry's mark changed. The listing's record has no access window, so
    /// its mark stands until the row or a filled-in state changes.
    static bool Mark(Entry entry, IReadOnlyList<ListedItem> listed) {
        var tone = PullRequestTones.Strongest(listed.Select(item => ListedTone(entry.StateOf(item))));
        var nextTone = tone == PullRequestTone.None ? null : (PullRequestTone?)tone;
        RailPullRequestSummary? summary = listed.Count == 0 ? null : new(listed.Select(item => new RailPullRequestMenuItem(
            item.Subject, item.Title, LifecycleLabel(entry.StateOf(item)))).ToArray());
        if (entry.Access is null && entry.Tone == nextTone
            && (entry.Summary is null ? summary is null : summary is not null && SameSummary(entry.Summary, summary))) return false;
        entry.Tone = nextTone;
        entry.DropSummary();
        entry.Summary = summary;
        return true;
    }

    /// The PR's state as a listing words it.
    static string? StateOf(PullRequestOverviewDto overview) =>
        overview is { Lifecycle: "open", IsDraft: true } ? "draft" : overview.Lifecycle;

    /// The listing carries no checks or mergeability, so an open PR reads as an overview without them does.
    static PullRequestTone ListedTone(string? state) => state switch {
        "merged" => PullRequestTone.Merged,
        "closed" => PullRequestTone.Closed,
        "draft" => PullRequestTone.Draft,
        "open" => PullRequestTone.Ready,
        _ => PullRequestTone.None,
    };

    /// Signed out, a lost subject, a refused or invalid access window, or a reader that changed under the
    /// read: the session's PRs can no longer be shown, as opposed to a read that merely failed this time.
    static bool Revokes<T>(PullRequestRead<T> read) where T : class =>
        read.Kind is PullRequestReadKind.SignedOut or PullRequestReadKind.SubjectUnavailable
        || read.AccessFailure is "denied" or "invalid"
        || read.Reason is "identity_changed" or "integration_changed" or "no_reader";

    static DateTime? Refused<T>(PullRequestRead<T> read) where T : class => read.StatusCode == 429 ? read.RetryAt : null;

    /// The refused read keeps the last tone, as any miss does, and goes again once the hold lapses
    /// rather than on its session's cadence.
    void Hold(string session, long version, DateTime until) {
        lock (_lock) {
            // A zero Retry-After, or a date already past, would otherwise re-send the refused read at once.
            var floor = _time.GetUtcNow().UtcDateTime + MinimumHold;
            if (until < floor) until = floor;
            if (until > _heldUntil) _heldUntil = until;
            if (LiveEntry(session, version) is { } entry) entry.ReadAt = null;
        }
    }

    /// A read in flight when another session was refused sends nothing more until the hold lapses,
    /// and goes again whole after it. One whose session is not the viewer's to read any more stops too.
    bool Held(string session, long version) {
        lock (_lock) {
            if (_time.GetUtcNow().UtcDateTime >= _heldUntil && _kept.Contains(session)) return false;
            if (LiveEntry(session, version) is { } entry) entry.ReadAt = null;
            return true;
        }
    }

    async Task ReadAsync(string session, long version, CancellationToken ct) {
        try {
            // Only a read that succeeds settles the session: a failed one must not stop the timer for good.
            lock (_lock) {
                if (LiveEntry(session, version) is not { } entry) return;
                entry.Settled = false;
            }
            var capability = await _source.DiscoverAsync(false, ct).ConfigureAwait(false);
            if (capability.Kind != PullRequestCapabilityKind.Supported) {
                // Signed out, or a server without overviews, is a verdict; an unreachable one is not.
                if (capability.Kind != PullRequestCapabilityKind.Unavailable) Clear(session, version);
                return;
            }
            IReadOnlyList<PullRequestSubjectDto>? missing;
            lock (_lock) {
                if (LiveEntry(session, version) is not { } entry) return;
                missing = entry.Listed is null ? null : entry.Missing.Where(entry.IsUnresolved).ToList();
            }
            if (missing is not null) {
                await FillInAsync(session, version, missing, ct).ConfigureAwait(false);
                return;
            }
            if (Held(session, version)) return;
            var links = await _source.ListAsync(session, ct).ConfigureAwait(false);
            if (links.Kind != PullRequestReadKind.Ready || links.Data is null) {
                if (Refused(links) is { } until) Hold(session, version, until);
                else if (Revokes(links)) Clear(session, version);
                return;
            }
            var revealed = new List<(PullRequestLinkDto Link, PullRequestRead<PullRequestOverviewDto> Read)>();
            var denied = false;
            var missed = false;
            foreach (var link in links.Data.Items.DistinctBy(PullRequestWire.Subject)) {
                // A denial already read outranks the PRs this read cannot reach.
                if (Held(session, version)) {
                    if (denied) Clear(session, version);
                    return;
                }
                var read = await _source.OverviewAsync(session, PullRequestWire.Subject(link), ct).ConfigureAwait(false);
                if (Refused(read) is { } until) {
                    if (denied) Clear(session, version);
                    Hold(session, version, until);
                    return;
                }
                // The same gate the reader applies: a read past its access window reveals nothing.
                if (read.CanReveal(_time)) revealed.Add((link, read));
                else if (Revokes(read)) denied = true;
                else missed = true;
            }
            // A denial clears the tone, as the card does, whatever the session's other PRs read. A
            // miss on any PR keeps the last tone whole: the readable remainder alone could only
            // understate it.
            if (denied) Clear(session, version);
            else if (!missed) Settle(session, version, revealed);
        } catch (OperationCanceledException) {
        } finally {
            lock (_lock) _inFlight.Remove(session);
            // A refresh may have invalidated this read while it was in flight, and a read held back
            // for a free slot is due now.
            Tick();
        }
    }

    /// Reads the states a listing left out. The listing has already shown these PRs, so a PR that
    /// cannot be read stays with an unknown state rather than leaving the row.
    async Task FillInAsync(string session, long version, IReadOnlyList<PullRequestSubjectDto> missing, CancellationToken ct) {
        var missed = false;
        foreach (var subject in missing) {
            if (Held(session, version)) return;
            lock (_lock) {
                if (LiveEntry(session, version) is not { } live) return;
                // The listing may have gained the state while the PRs before this one were read.
                if (!live.Missing.Contains(subject)) continue;
            }
            var read = await _source.OverviewAsync(session, subject, ct).ConfigureAwait(false);
            if (Refused(read) is { } until) {
                Hold(session, version, until);
                return;
            }
            var state = read.CanReveal(_time) ? StateOf(read.Data!) : null;
            missed |= state is null;
            if (state is not null || Revokes(read)) FillIn(session, version, subject, state);
        }
        lock (_lock) {
            if (!missed && LiveEntry(session, version) is { } entry)
                entry.Settled = entry.Missing.All(s => entry.Filled.GetValueOrDefault(s) is "merged" or "closed");
        }
    }

    void FillIn(string session, long version, PullRequestSubjectDto subject, string? state) {
        lock (_lock) {
            // The listing may have gained the state, or dropped the PR, while it was being read.
            if (LiveEntry(session, version) is not { Listed: { } listed } entry || !entry.Missing.Contains(subject)) return;
            if (state is null || entry.Observed.GetValueOrDefault(subject).State != "merged") entry.Observed.Remove(subject);
            if (state is null) entry.Filled.Remove(subject);
            else entry.Filled[subject] = state;
            if (!Mark(entry, listed)) return;
            Publish();
            PublishSummaries();
        }
    }

    /// Every PR of the session read: its tone, and a summary held for as long as all of them stay revealable.
    void Settle(string session, long version, List<(PullRequestLinkDto Link, PullRequestRead<PullRequestOverviewDto> Read)> revealed) {
        lock (_lock) {
            if (LiveEntry(session, version) is not { } entry) return;
            var tone = PullRequestTones.Strongest(revealed.Select(r => PullRequestTones.From(r.Read.Data!)));
            entry.Tone = tone == PullRequestTone.None ? null : tone;
            entry.Settled = revealed.Count > 0 && revealed.All(r => r.Read.Data!.Lifecycle is "merged" or "closed");
            Publish();
            if (revealed.Count == 0) {
                entry.Summary = null;
                entry.Access  = null;
            } else if (revealed.All(r => r.Read.CanReveal(_time))) {
                var summary = new RailPullRequestSummary(revealed.Select(r => new RailPullRequestMenuItem(
                    PullRequestWire.Subject(r.Link), r.Read.Data!.Title ?? r.Link.Title, LifecycleLabel(r.Read.Data!.Lifecycle, r.Read.Data!.IsDraft))).ToArray());
                if (entry.Summary is not { } previous || !SameSummary(previous, summary)) entry.Summary = summary;
                entry.Access = (_time.GetTimestamp(), revealed.Min(r => r.Read.RemainingSeconds(_time)));
            }
            PublishSummaries();
        }
    }

    static string LifecycleLabel(string? lifecycle, bool? isDraft = null) => lifecycle switch {
        "merged" => "Merged",
        "closed" => "Closed",
        "draft" => "Draft",
        "open" when isDraft == true => "Draft",
        "open" => "Open",
        _ => "Unknown",
    };

    void Clear(string session, long version) {
        lock (_lock) {
            if (LiveEntry(session, version) is not { } entry) return;
            entry.Settled = false;
            if (entry.Listed is { } listed) {
                // The listing itself is not in question, only the states read here.
                entry.Filled.Clear();
                entry.Observed.Clear();
                Mark(entry, listed);
            } else {
                entry.Tone = null;
                entry.DropSummary();
            }
            Publish();
            PublishSummaries();
        }
    }

    void PublishSummaries() {
        var summaries = _entries.Where(e => e.Value.Summary is not null).ToDictionary(e => e.Key, e => e.Value.Summary!, StringComparer.Ordinal);
        if (_summaryPublished.Value.Count == summaries.Count
            && _summaryPublished.Value.All(p => summaries.GetValueOrDefault(p.Key) is { } next && SameSummary(next, p.Value))) return;
        _summaryPublished.OnNext(summaries.Count == 0 ? FrozenDictionary<string, RailPullRequestSummary>.Empty
            : summaries.ToFrozenDictionary(StringComparer.Ordinal));
    }

    static bool SameSummary(RailPullRequestSummary left, RailPullRequestSummary right) =>
        left.MenuItems.SequenceEqual(right.MenuItems);

    void Publish() {
        var tones = _entries.Where(e => e.Value.Tone is not null).ToArray();
        _published.OnNext(tones.Length == 0
            ? FrozenDictionary<string, PullRequestTone>.Empty
            : tones.ToFrozenDictionary(e => e.Key, e => e.Value.Tone!.Value, StringComparer.Ordinal));
    }

    sealed class MapEquality : IEqualityComparer<IReadOnlyDictionary<string, PullRequestTone>> {
        public bool Equals(IReadOnlyDictionary<string, PullRequestTone>? x, IReadOnlyDictionary<string, PullRequestTone>? y) =>
            x is not null && y is not null && x.Count == y.Count && x.All(kv => y.TryGetValue(kv.Key, out var v) && v == kv.Value);
        public int GetHashCode(IReadOnlyDictionary<string, PullRequestTone> obj) => obj.Count;
    }

    public void Dispose() {
        lock (_lock) { _disposed = true; _cancel.Cancel(); }
        _timer.Dispose();
        _subscriptions.Dispose();
        _published.OnCompleted();
        _summaryPublished.OnCompleted();
        _cancel.Dispose();
    }
}
