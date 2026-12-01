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
/// settle delay, a wake-up is overdue, or a sign-in completes. Nothing else polls.
public sealed class PendingWakeUps : IDisposable {
    /// The server claims a due wake-up and then sends it, so the read at the fire time can still list it.
    public static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan OverdueEvery = TimeSpan.FromMinutes(1);
    /// The server's default late-delivery grace: past it, a wake-up no read has confirmed is gone either way.
    public static readonly TimeSpan UnconfirmedExpiry = TimeSpan.FromHours(1);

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
    /// A signed-out read, or a server with wake-ups switched off: nothing reads until a sign-in completes.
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

    /// The moments a session's listing asks to be read again: each wake-up's fire time, then its settle delay, then
    /// every overdue interval for as long as the server still lists it.
    static IEnumerable<DateTimeOffset> ReadMoments(SessionWakeUps wakeUps, DateTimeOffset? attempted) {
        foreach (var item in wakeUps.Items) {
            var settled = item.FireAt + SettleDelay;
            if (attempted is not { } at || at < item.FireAt) yield return item.FireAt;
            else if (at < settled) yield return settled;
            else yield return at + OverdueEvery;
        }
    }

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
        List<(string Session, long Version)> due = [];
        CancellationToken ct;
        lock (_lock) {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            ct = _cancel.Token;
            if (Expire(now)) Publish();
            if (!_halted)
                foreach (var (session, entry) in _entries) {
                    if (_inFlight.Contains(session)) continue;
                    if (!entry.Due && !(entry.Value is { } value && ReadMoments(value, entry.AttemptedAt).Any(at => at <= now))) continue;
                    entry.Due = false;
                    entry.AttemptedAt = now;
                    _inFlight.Add(session);
                    due.Add((session, entry.Version));
                }
            ScheduleNext(now);
        }
        foreach (var (session, version) in due) _ = ReadAsync(session, version, ct);
    }

    /// Under the lock. A wake-up no read has listed since its fire time is dropped once the server would have dropped it,
    /// but only after a read was tried since then: an app waking from sleep reads before it gives up on anything.
    bool Expire(DateTimeOffset now) {
        var changed = false;
        foreach (var entry in _entries.Values) {
            if (entry.Value is not { } value) continue;
            var kept = value.Items.Where(item => !(value.ReadAt < item.FireAt && entry.AttemptedAt >= item.FireAt
                && now >= item.FireAt + UnconfirmedExpiry)).ToList();
            if (kept.Count == value.Items.Count) continue;
            entry.Value = kept.Count == 0 ? null : value with { Items = kept };
            changed = true;
        }
        return changed;
    }

    /// Under the lock. Arms the timer for the earliest moment a drain could find work: a read a listing asks for, or
    /// an unconfirmed wake-up's expiry. A session with a read in flight is armed again when that read settles.
    void ScheduleNext(DateTimeOffset now) {
        DateTimeOffset? next = null;
        void Consider(DateTimeOffset at) { if (next is not { } current || at < current) next = at; }
        foreach (var (session, entry) in _entries) {
            if (entry.Value is not { } value) continue;
            if (!_halted && !_inFlight.Contains(session))
                foreach (var at in ReadMoments(value, entry.AttemptedAt)) Consider(at);
            foreach (var item in value.Items.Where(item => value.ReadAt < item.FireAt)) Consider(item.FireAt + UnconfirmedExpiry);
        }
        var wait = next is not { } moment ? Timeout.InfiniteTimeSpan
            : moment - now < MinimumWake ? MinimumWake
            : moment - now > MaximumWake ? MaximumWake : moment - now;
        _timer.Change(wait, Timeout.InfiniteTimeSpan);
    }

    async Task ReadAsync(string session, long version, CancellationToken ct) {
        try {
            var read = await _source.ReadAsync(session, ct).ConfigureAwait(false);
            Apply(session, version, read);
        } catch (OperationCanceledException) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: wake-ups: {ex.Message}");
        } finally {
            lock (_lock) _inFlight.Remove(session);
            Tick();
        }
    }

    void Apply(string session, long version, SessionWakeUpsRead read) {
        lock (_lock) {
            if (_disposed || !_entries.TryGetValue(session, out var entry) || entry.Version != version) return;
            switch (read.Kind) {
                case SessionWakeUpsReadKind.Ready:
                    var items = read.WakeUps
                        .Where(w => w.State is "pending" or "claimed")
                        .OrderBy(w => w.FireAt).ThenBy(w => w.WakeUpId)
                        .Select(w => new PendingWakeUp(w.WakeUpId, w.FireAt, w.Prompt, w.State == "claimed"))
                        .ToList();
                    entry.Value = items.Count == 0 ? null : new SessionWakeUps(items, _time.GetUtcNow());
                    break;
                case SessionWakeUpsReadKind.Refused:
                    entry.Value = null;
                    break;
                case SessionWakeUpsReadKind.Unsupported or SessionWakeUpsReadKind.SignedOut:
                    _halted = true;
                    foreach (var each in _entries.Values) each.Value = null;
                    break;
                default:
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
