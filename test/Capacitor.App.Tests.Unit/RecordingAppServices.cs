using System.Reactive.Subjects;
using Capacitor.App.Services;

namespace Capacitor.App.Tests.Unit;

/// Recording IAppNotifier — every warning is appended to Notified, every confirmation to
/// Succeeded, and both are pushed through Messages. Services notify from pool threads, so the
/// lists are locked snapshots.
sealed class RecordingNotifier : IAppNotifier {
    readonly Lock _lock = new();
    readonly Subject<AppNotice> _messages = new();
    readonly List<string> _notified = [];
    readonly List<string> _succeeded = [];
    public IObservable<AppNotice> Messages => _messages;
    public IReadOnlyList<string> Notified { get { lock (_lock) return [.. _notified]; } }
    public IReadOnlyList<string> Succeeded { get { lock (_lock) return [.. _succeeded]; } }
    public void Notify(string message) {
        lock (_lock) _notified.Add(message);
        _messages.OnNext(new(message));
    }
    public void NotifySuccess(string message) {
        lock (_lock) _succeeded.Add(message);
        _messages.OnNext(new(message, AppNoticeKind.Success));
    }
}

/// Recording IUrlOpener — records every URL passed to Open, optionally throwing to exercise the
/// opener-exception banner path.
sealed class RecordingOpener : IUrlOpener {
    public readonly List<string> Opened = [];
    public Exception? ThrowOnOpen;
    public void Open(string url) {
        Opened.Add(url);
        if (ThrowOnOpen is not null) throw ThrowOnOpen;
    }
}

/// AgentActionService's confirm-then-force seam, gated by a per-call
/// TaskCompletionSource — mirrors ScriptedLocalControlOps's queue idiom so a test arms the NEXT
/// call's answer (or holds it open) before triggering it. Every invocation's label is recorded,
/// which is also how "confirm seam never invoked" is asserted for a non-protected stop.
sealed class RecordingConfirmer {
    readonly Queue<TaskCompletionSource<bool>> _confirms = new();
    public readonly List<string> Prompted = [];

    public TaskCompletionSource<bool> Arm() {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirms.Enqueue(tcs);
        return tcs;
    }

    public void Queue(bool result) => Arm().SetResult(result);

    public Func<string, Task<bool>> Confirm => label => {
        Prompted.Add(label);
        if (_confirms.Count == 0) throw new InvalidOperationException("RecordingConfirmer: unscripted confirm call");
        return _confirms.Dequeue().Task;
    };
}

/// Default confirmForceStop for suites that never exercise a protected kind (every dto/entry
/// they build uses kind "agent") — any invocation is therefore a bug, so it throws loudly rather
/// than silently answering, doubling as a passive "confirm seam never invoked" assertion across
/// every test that uses it.
static class NeverConfirm {
    public static Func<string, Task<bool>> Confirm => _ =>
        throw new InvalidOperationException("confirmForceStop invoked unexpectedly — kind should have been \"agent\"");
}
