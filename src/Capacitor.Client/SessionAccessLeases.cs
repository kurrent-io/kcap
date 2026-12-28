using System.Reactive.Concurrency;
using System.Reactive.Linq;

namespace Capacitor.Client;

/// Holds a session access lease for every session in the latest map, and gives back each one that leaves it.
/// A map can arrive on any thread while the holder is disposed, so both take the lock, and none is taken after disposal.
public sealed class SessionAccessLeases : IDisposable {
    readonly Dictionary<string, IDisposable> _leases = new(StringComparer.Ordinal);
    readonly Lock _lock = new();
    readonly IDisposable _subscription;
    bool _disposed;

    public SessionAccessLeases(IObservable<IReadOnlyDictionary<string, string>> sessions,
            Func<string, IDisposable> acquire, IScheduler scheduler) {
        _subscription = sessions.ObserveOn(scheduler).Subscribe(current => {
            lock (_lock) {
                if (_disposed) return;

                foreach (var id in _leases.Keys.Where(id => !current.ContainsKey(id)).ToArray()) {
                    _leases[id].Dispose();
                    _leases.Remove(id);
                }
                foreach (var id in current.Keys)
                    if (!_leases.ContainsKey(id)) _leases.Add(id, acquire(id));
            }
        });
    }

    public void Dispose() {
        _subscription.Dispose();
        lock (_lock) {
            _disposed = true;
            foreach (var lease in _leases.Values) lease.Dispose();
            _leases.Clear();
        }
    }
}
