using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace Capacitor.App.Services;

public enum AppNoticeKind { Warning, Success }

public sealed record AppNotice(string Message, AppNoticeKind Kind = AppNoticeKind.Warning);

public interface IAppNotifier {
    IObservable<AppNotice> Messages { get; }
    /// A warning: something the user asked for did not happen.
    void Notify(string message);
    /// A confirmation of something the user asked for, where the screen alone would not show it.
    void NotifySuccess(string message);
}

/// Replay-0: a message emitted before a subscriber attaches is lost to the UI — the accepted
/// missed-banner-while-hidden limitation. A warning ALSO goes to Console.Error, which is the only
/// channel that survives a hidden main window; a confirmation has nothing to say once it is missed.
public sealed class AppNotifier : IAppNotifier {
    readonly Subject<AppNotice> _messages = new();

    // Producers are concurrent Task.Run bodies (AgentActionService's per-agent stops, pause ops,
    // etc.) — Rx's grammar requires OnNext calls to a single Subject be serialized (never
    // overlapping), and a bare Subject does not do this itself. ONE lock around both effects also
    // keeps the stderr line and the pushed message in the same relative order across threads.
    readonly Lock _lock = new();

    public IObservable<AppNotice> Messages => _messages.AsObservable();

    public void Notify(string message) {
        lock (_lock) {
            Console.Error.WriteLine($"kcap: {message}");
            _messages.OnNext(new(message));
        }
    }

    public void NotifySuccess(string message) {
        lock (_lock) _messages.OnNext(new(message, AppNoticeKind.Success));
    }
}
