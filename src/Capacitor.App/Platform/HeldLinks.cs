namespace Capacitor.App.Platform;

/// Links raised with nobody listening are kept, in order, and handed to the next listener on the thread that adds it.
public sealed class HeldLinks {
    // A link is a click: a flood of them while nothing listens is not worth keeping past the latest few.
    const int Capacity = 16;

    readonly Lock _gate = new();
    readonly Queue<string> _held = new();
    Action<string>? _listeners;

    public void Listen(Action<string>? listener) {
        if (listener is null) return;
        string[] deliver;
        lock (_gate) {
            _listeners += listener;
            deliver = [.. _held];
            _held.Clear();
        }
        foreach (var link in deliver) listener(link);
    }

    public void Ignore(Action<string>? listener) {
        lock (_gate) _listeners -= listener;
    }

    public void Raise(string link) {
        Action<string>? listeners;
        lock (_gate) {
            listeners = _listeners;
            if (listeners is null) {
                if (_held.Count == Capacity) _held.Dequeue();
                _held.Enqueue(link);
            }
        }
        listeners?.Invoke(link);
    }
}
