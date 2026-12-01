using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.Cli.Core.WakeUps;
using DynamicData;

namespace Capacitor.App.Services;

/// The pending wake-ups of every hosted agent the viewer owns, keyed by session id. A session is read only when
/// something can have changed: it appears, its turn ends, a caller asks, one of its wake-ups reaches its fire time or
/// settle delay, a wake-up is overdue, a failed read is due a retry, or a sign-in completes. Nothing else reads.
public sealed class PendingWakeUps : IDisposable {
    /// The server claims a due wake-up and then sends it, so the read at the fire time can still list it.
    public static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan OverdueEvery = TimeSpan.FromMinutes(1);
    /// The server's default late-delivery grace: past it, a wake-up no read has confirmed is gone either way.
    public static readonly TimeSpan UnconfirmedExpiry = TimeSpan.FromHours(1);
    /// A system timer counts no time the machine spends asleep, so while anything is held the store never waits on
    /// one for longer than this: a wait armed for a fire time hours out would otherwise fire hours late after a sleep.
    /// A wake with nothing due reads nothing.
    public static readonly TimeSpan WakeCap = TimeSpan.FromSeconds(15);
    /// A failed read is retried after one overdue interval, doubling up to this.
    static readonly TimeSpan RetryCap = TimeSpan.FromMinutes(15);

    /// A deadline already past still waits this long, so rounding cannot spin the timer.
    static readonly TimeSpan MinimumWake = TimeSpan.FromMilliseconds(10);
    /// The longest delay a system timer accepts is just under 2^32 ms.
    static readonly TimeSpan MaximumWake = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// The version is reissued on a sign-in, so a read started before it recognises its result as stale.
    sealed class Entry(long version, string status, bool? awaitingInput) {
        public long            Version = version;
        public string          Status = status;
        public bool?           AwaitingInput = awaitingInput;
        public bool            Due = true;
        public DateTimeOffset? AttemptedAt;
        /// Reads in a row that got no usable answer: unreachable, or signed out.
        public int             Failures;
        public SessionWakeUps? Value;
    }

    readonly IWakeUpSource _source;
    readonly TimeProvider _time;
    readonly Lock _lock = new();
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    /// Outlives a removed entry: a session listed again waits for the read it still has in flight.
    readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    readonly BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>> _published = new(FrozenDictionary<string, SessionWakeUps>.Empty);
    readonly CompositeDisposable _subscriptions = new();
    readonly CancellationTokenSource _cancel = new();
    readonly ITimer _timer;
    long _nextVersion;
    /// A server with wake-ups switched off: nothing reads until a sign-in completes.
    bool _halted;
    bool _disposed;

    public PendingWakeUps(IAgentDirectory directory, IWakeUpSource source, TimeProvider time, IObservable<Unit>? signInCompleted = null) {
        _source = source;
        _time = time;
        // Created before the subscription, whose first emission drains and arms it.
        _timer = time.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        directory.Rows.Connect().ToCollection()
            .CombineLatest(directory.LocalDaemonOnAppServer, (rows, localOnAppServer) => rows
                .Where(row => Readable(row, localOnAppServer))
                .OrderBy(row => row.Origin)
                .DistinctBy(row => row.SessionId!, StringComparer.Ordinal)
                .ToList())
            .Subscribe(OnRows)
            .DisposeWith(_subscriptions);
        signInCompleted?.Subscribe(_ => OnSignIn()).DisposeWith(_subscriptions);
    }

    /// Only a hosted agent can be woken, and the server lists a session's wake-ups to its owner alone. A remote row
    /// carries no owner until the server's listing merges into it, and may be a teammate's. A local row's session id
    /// names a session on the app's server only while the daemon reports that server.
    internal static bool Readable(AgentRow row, bool localOnAppServer) =>
        row is { SessionId.Length: > 0, IsAttached: false } && !AgentRow.IsTerminalStatus(row.Status) && row.Origin switch {
            AgentOrigin.Local  => localOnAppServer && row.OwnerIsViewer != false,
            AgentOrigin.Remote => row.OwnerIsViewer == true,
            _                  => false,
        };

    public IObservable<IReadOnlyDictionary<string, SessionWakeUps>> Changes => _published;

    public IReadOnlyDictionary<string, SessionWakeUps> Current => _published.Value;

    /// Reads the session again, now or right after the read in flight; a session that is not readable is ignored.
    public void Refresh(string? sessionId) {
        if (sessionId is null) return;
        lock (_lock) {
            if (_disposed || !_entries.TryGetValue(sessionId, out var entry)) return;
            entry.Due = true;
        }
        Tick();
    }

    void OnRows(List<AgentRow> rows) {
        lock (_lock) {
            if (_disposed) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows) {
                var session = row.SessionId!;
                seen.Add(session);
                if (!_entries.TryGetValue(session, out var entry)) {
                    _entries[session] = new Entry(++_nextVersion, row.Status, row.AwaitingInput);
                    continue;
                }
                // An agent schedules a wake-up and then ends its turn.
                if (entry.AwaitingInput != true && row.AwaitingInput == true || entry.Status != "Idle" && row.Status == "Idle") entry.Due = true;
                entry.Status = row.Status;
                entry.AwaitingInput = row.AwaitingInput;
            }
            var removed = false;
            foreach (var session in _entries.Keys.Where(session => !seen.Contains(session)).ToList()) {
                removed |= _entries[session].Value is not null;
                _entries.Remove(session);
            }
            if (removed) Publish();
        }
        Tick();
    }

    void OnSignIn() {
        lock (_lock) {
            if (_disposed) return;
            _halted = false;
            foreach (var entry in _entries.Values) {
                entry.Version = ++_nextVersion;
                entry.Value = null;
                entry.AttemptedAt = null;
                entry.Due = true;
            }
            Publish();
        }
        Tick();
    }

    /// The moments a session asks to be read again: for each pending wake-up its fire time, then its settle delay, then
    /// every overdue interval, with one read at the point the server would have dropped it. While reads keep failing,
    /// the backed-off retry stands in for all but that last read.
    static IEnumerable<DateTimeOffset> ReadMoments(Entry entry) {
        var attempted = entry.AttemptedAt;
        var retrying = entry.Failures > 0 && attempted is not null;
        if (retrying) yield return attempted!.Value + RetryAfter(entry.Failures);
        if (entry.Value is not { } value) yield break;
        foreach (var item in value.Items) {
            var settled = item.FireAt + SettleDelay;
            var expires = item.FireAt + UnconfirmedExpiry;
            if (retrying) {
                if (attempted < expires) yield return expires;
            } else if (attempted is not { } at || at < item.FireAt) yield return item.FireAt;
            else if (at < settled) yield return settled;
            else if (at < expires && at + OverdueEvery > expires) yield return expires;
            else yield return at + OverdueEvery;
        }
    }

    static TimeSpan RetryAfter(int failures) =>
        TimeSpan.FromTicks(Math.Min(OverdueEvery.Ticks << Math.Min(failures - 1, 4), RetryCap.Ticks));

    const int Idle = 0, Draining = 1, DrainAgain = 2;
    int _drainState;

    /// One drain at a time, iterative, as <see cref="PullRequestToneCache"/> runs it: a read that finishes without
    /// awaiting calls back in from its own stack, and a request made as the drain exits is never lost.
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
                Volatile.Write(ref _drainState, Draining);
            }
        } catch {
            Volatile.Write(ref _drainState, Idle);
            throw;
        }
    }

    void Drain() {
        List<(string Session, long Version, DateTimeOffset Requested)> due = [];
        CancellationToken ct;
        lock (_lock) {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            ct = _cancel.Token;
            if (Expire(now)) Publish();
            if (!_halted)
                foreach (var (session, entry) in _entries) {
                    if (_inFlight.Contains(session)) continue;
                    if (!entry.Due && !ReadMoments(entry).Any(at => at <= now)) continue;
                    entry.Due = false;
                    entry.AttemptedAt = now;
                    _inFlight.Add(session);
                    due.Add((session, entry.Version, now));
                }
            ScheduleNext(now);
        }
        foreach (var (session, version, requested) in due) _ = ReadAsync(session, version, requested, ct);
    }

    /// Under the lock. A wake-up is dropped once the server would have dropped it, when no read has listed it since that
    /// point and one was tried after it: an app waking from sleep, or a read still in flight, reads before giving up.
    bool Expire(DateTimeOffset now) {
        var changed = false;
        foreach (var (session, entry) in _entries) {
            if (entry.Value is not { } value || _inFlight.Contains(session)) continue;
            var kept = value.Items.Where(item => {
                var expires = item.FireAt + UnconfirmedExpiry;
                return !(now >= expires && value.ReadAt < expires && entry.AttemptedAt >= expires);
            }).ToList();
            if (kept.Count == value.Items.Count) continue;
            entry.Value = kept.Count == 0 ? null : value with { Items = kept };
            changed = true;
        }
        return changed;
    }

    /// Under the lock. Arms the timer for the earliest moment a drain could find work, never further out than the wake
    /// cap while anything is held. A session with a read in flight is armed again when that read settles.
    void ScheduleNext(DateTimeOffset now) {
        DateTimeOffset? next = null;
        void Consider(DateTimeOffset at) { if (next is not { } current || at < current) next = at; }
        var holds = false;
        foreach (var (session, entry) in _entries) {
            holds |= entry.Value is not null || entry.Failures > 0;
            if (!_halted && !_inFlight.Contains(session))
                foreach (var at in ReadMoments(entry)) Consider(at);
        }
        if (holds) Consider(now + WakeCap);
        var wait = next is not { } moment ? Timeout.InfiniteTimeSpan
            : moment - now < MinimumWake ? MinimumWake
            : moment - now > MaximumWake ? MaximumWake : moment - now;
        _timer.Change(wait, Timeout.InfiniteTimeSpan);
    }

    async Task ReadAsync(string session, long version, DateTimeOffset requested, CancellationToken ct) {
        try {
            var read = await _source.ReadAsync(session, ct).ConfigureAwait(false);
            Apply(session, version, requested, read);
        } catch (OperationCanceledException) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: wake-ups: {ex.Message}");
            Apply(session, version, requested, SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));
        } finally {
            lock (_lock) _inFlight.Remove(session);
            Tick();
        }
    }

    void Apply(string session, long version, DateTimeOffset requested, SessionWakeUpsRead read) {
        lock (_lock) {
            if (_disposed || !_entries.TryGetValue(session, out var entry) || entry.Version != version) return;
            switch (read.Kind) {
                case SessionWakeUpsReadKind.Ready:
                    var items = read.WakeUps
                        .Where(w => w.State is "pending" or "claimed")
                        .OrderBy(w => w.FireAt).ThenBy(w => w.WakeUpId)
                        .Select(w => new PendingWakeUp(w.WakeUpId, w.FireAt, w.Prompt, w.State == "claimed"))
                        .ToList();
                    entry.Failures = 0;
                    entry.Value = items.Count == 0 ? null : new SessionWakeUps(items, requested);
                    break;
                case SessionWakeUpsReadKind.Refused:
                    entry.Failures = 0;
                    entry.Value = null;
                    break;
                // Reads still in flight answer under a version that no longer matches, so none restores a wake-up.
                case SessionWakeUpsReadKind.Unsupported:
                    _halted = true;
                    foreach (var each in _entries.Values) {
                        each.Version = ++_nextVersion;
                        each.Value = null;
                        each.Failures = 0;
                    }
                    break;
                // A failed token refresh reads as signed out too, so what the old credential read goes, and every
                // session is tried again later under whatever credential then works.
                case SessionWakeUpsReadKind.SignedOut:
                    var now = _time.GetUtcNow();
                    foreach (var each in _entries.Values) {
                        each.Version = ++_nextVersion;
                        each.Value = null;
                        each.AttemptedAt = now;
                        each.Failures++;
                    }
                    break;
                case SessionWakeUpsReadKind.Unreachable:
                default:
                    entry.Failures++;
                    return;
            }
            Publish();
        }
    }

    /// Under the lock; publishes only a change of content.
    void Publish() {
        var map = _entries.Where(e => e.Value.Value is not null)
            .ToFrozenDictionary(e => e.Key, e => e.Value.Value!, StringComparer.Ordinal);
        var current = _published.Value;
        if (current.Count == map.Count && map.All(kv => kv.Value.SameAs(current.GetValueOrDefault(kv.Key)))) return;
        _published.OnNext(map.Count == 0 ? FrozenDictionary<string, SessionWakeUps>.Empty : map);
    }

    public void Dispose() {
        lock (_lock) {
            if (_disposed) return;
            _disposed = true;
            _cancel.Cancel();
        }
        _timer.Dispose();
        _subscriptions.Dispose();
        _published.OnCompleted();
        _cancel.Dispose();
    }
}
