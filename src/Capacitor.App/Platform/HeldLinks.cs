namespace Capacitor.App.Platform;

/// Links raised with nobody listening are kept, in order, and handed to the next listener on the thread that adds it.
/// Listeners run under the gate, which keeps a link raised meanwhile behind the held ones, so they must only hand off.
public sealed class HeldLinks {
    // A link is a click: a flood of them while nothing listens is not worth keeping past the latest few.
    const int Capacity = 16;

    readonly Lock _gate = new();
    readonly Queue<string> _held = new();
    Action<string>? _listeners;

    public void Listen(Action<string>? listener) {
        if (listener is null) return;
        lock (_gate) {
            _listeners += listener;
            while (_held.TryDequeue(out var link)) listener(link);
        }
    }

    public void Ignore(Action<string>? listener) {
        lock (_gate) _listeners -= listener;
    }

    public void Raise(string link) {
        lock (_gate) {
            if (_listeners is { } listeners) {
                listeners(link);
                return;
            }
            if (_held.Count == Capacity) _held.Dequeue();
            _held.Enqueue(link);
        }
    }
}
