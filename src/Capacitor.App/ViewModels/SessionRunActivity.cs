using System.Collections.Frozen;
using System.Reactive.Disposables;
using System.Reactive.Subjects;

namespace Capacitor.App.ViewModels;

/// What each session's transcript shows running, by source-scoped row key. Closing a workspace hands
/// its session to a transcript monitor until the session ends or the workspace reopens. Every call is
/// on the UI thread.
public sealed class SessionRunActivity(
        Func<string, Action<RunningWork>, Action, TranscriptFeedHandoff?, IDisposable>? watch = null) : IDisposable {
    readonly BehaviorSubject<IReadOnlyDictionary<string, RunningWork>> _running = new(FrozenDictionary<string, RunningWork>.Empty);
    readonly Dictionary<string, List<Registration>> _byKey = new(StringComparer.Ordinal);
    bool _disposed;

    sealed class Registration : IDisposable {
        public RunningWork Work;
        public bool Detached;
        /// A monitor reports what it read, so a detached registration always counts.
        public Func<bool> Seeded = () => true;
        public bool Counts => Detached || Seeded();
        public readonly SerialDisposable Watch = new();
        public IDisposable Tracking = Disposable.Empty;

        public void Dispose() {
            Tracking.Dispose();
            Watch.Dispose();
        }
    }

    public IObservable<IReadOnlyDictionary<string, RunningWork>> Running => _running;

    /// The newest registration that has read its transcript is the one counted: a reopened
    /// session's workspace starts with no rows, and counting it before its first read drops the
    /// session's subagents for a moment, moving its rail row between status groups. The monitor
    /// it replaces keeps reporting until then. A teardown drops only its own entry.
    /// <paramref name="handOff"/> is asked only when a monitor takes over, for the feed to carry on from.
    public IDisposable Track(string rowKey, SessionRuns runs, Func<TranscriptFeedHandoff?>? handOff = null) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var registration = new Registration { Seeded = () => runs.Seeded };
        if (!_byKey.TryGetValue(rowKey, out var registrations)) _byKey[rowKey] = registrations = [];
        registrations.Add(registration);
        void Changed() {
            registration.Work = runs.Work;
            if (runs.Seeded) RetireMonitors(registrations, registration);
            Publish();
        }
        runs.Changed += Changed;
        registration.Tracking = Disposable.Create(() => runs.Changed -= Changed);
        Changed();
        return Disposable.Create(() => {
            registration.Tracking.Dispose();
            if (_disposed) return;
            // A workspace closed before its first read knows less than the monitor still running.
            var monitored = !runs.Seeded && registrations.Any(r => r.Detached);
            if (watch is not null && ReferenceEquals(registrations[^1], registration) && !monitored) {
                registration.Detached = true;
                RetireMonitors(registrations, registration);
                var handoff = handOff?.Invoke();
                try {
                    registration.Watch.Disposable = watch(rowKey, work => {
                        if (_disposed || !registrations.Contains(registration)) return;
                        registration.Work = work;
                        Publish();
                    }, Remove, handoff);
                } catch {
                    // The handed feed is owned by the monitor that failed to start; nothing else will close it.
                    handoff?.Feed.Dispose();
                    Remove();
                    throw;
                }
                return;
            }
            Remove();
        });

        void Remove() {
            if (!registrations.Remove(registration)) return;
            registration.Dispose();
            if (registrations.Count == 0) _byKey.Remove(rowKey);
            Publish();
        }
    }

    /// Only monitors older than the successor: a newer one outranks it.
    static void RetireMonitors(List<Registration> registrations, Registration successor) {
        var at = registrations.IndexOf(successor);
        foreach (var previous in registrations.Take(at).Where(r => r.Detached).ToArray()) {
            previous.Dispose();
            registrations.Remove(previous);
        }
    }

    static Registration Counted(List<Registration> registrations) =>
        registrations.LastOrDefault(r => r.Counts) ?? registrations[^1];

    void Publish() {
        var next = _byKey
            .Select(pair => (pair.Key, Counted(pair.Value).Work))
            .Where(pair => !pair.Work.IsIdle)
            .ToFrozenDictionary(pair => pair.Key, pair => pair.Work, StringComparer.Ordinal);
        var current = _running.Value;
        if (next.Count == current.Count && next.All(pair => current.GetValueOrDefault(pair.Key) == pair.Value)) return;
        _running.OnNext(next.Count == 0 ? FrozenDictionary<string, RunningWork>.Empty : next);
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        foreach (var registration in _byKey.Values.SelectMany(registrations => registrations))
            registration.Dispose();
        _byKey.Clear();
        Publish();
    }
}
