using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace Capacitor.App.Services;

public enum AppNoticeKind { Warning, Success }

/// A toast: an optional bold title over the message, which then reads as its muted subtitle. An
/// empty message leaves the title alone.
public sealed record AppNotice(string Message, AppNoticeKind Kind = AppNoticeKind.Warning, string? Title = null) {
    /// The one line stderr and tests see: the title, then the message when there is one.
    public string Text => Title is { Length: > 0 } title ? Message.Length > 0 ? $"{title}: {Message}" : title : Message;
}

public interface IAppNotifier {
    IObservable<AppNotice> Messages { get; }
    /// A warning: something the user asked for did not happen.
    void Notify(string message);
    /// A notice of any kind; a success confirms something the screen alone would not show.
    void Notify(AppNotice notice);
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

    public void Notify(string message) => Notify(new AppNotice(message));

    public void Notify(AppNotice notice) {
        lock (_lock) {
            if (notice.Kind == AppNoticeKind.Warning) Console.Error.WriteLine($"kcap: {notice.Text}");
            _messages.OnNext(notice);
        }
    }
}
