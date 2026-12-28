using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// Shared shell of a NEEDS YOU card. Setters are no-ops after disposal: the pipeline disposes a
/// card the instant its entry leaves the cache, and an in-flight submit continuation must not
/// notify a removed card.
public abstract class PendingCardViewModel : ReactiveObject, IDisposable {
    // CA1051: both fields are the shared shell every card subclass wires its own commands and
    // disposables into; a property indirection here buys nothing.
#pragma warning disable CA1051
    protected readonly CompositeDisposable Disposables = new();
    // canExecute feed; a BehaviorSubject rather than WhenAnyValue for the reason
    // SessionRailViewModel documents (headless ReactiveUI init ordering).
    protected readonly BehaviorSubject<bool> Busy = new(false);
#pragma warning restore CA1051
    readonly BehaviorSubject<bool> _answerable = new(true);
    readonly PendingPermissionRequest _entry;
    AgentViewerAccess? _viewer;

    /// The cache key: lane-scoped, so two lanes' ids can never collide in a card list.
    public string Key { get; }
    public string RequestId { get; }
    internal DateTimeOffset RequestedAt { get; }
    protected bool IsDisposed { get; private set; }

    public bool IsBusy {
        get;
        protected set {
            if (IsDisposed) return;
            this.RaiseAndSetIfChanged(ref field, value);
            Busy.OnNext(value);
        }
    }

    public string? ErrorText {
        get;
        protected set {
            if (IsDisposed) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    }

    /// False for a viewer the server has not given the right to answer this kind of prompt: the card shows read-only.
    public bool CanAnswer {
        get;
        private set {
            if (IsDisposed) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    } = true;

    /// Who a read-only card is waiting for; null while the viewer can answer it.
    public string? WaitingOn {
        get;
        private set {
            if (IsDisposed) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    }

    /// False where nobody here can answer: the card says where it waits and shows no answer controls.
    public bool OffersAnswers {
        get;
        private set {
            if (IsDisposed) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    } = true;

    /// A steered session shows the same prompt itself, and whichever answers first decides it.
    public bool AlsoAtTerminal {
        get;
        private set {
            if (IsDisposed) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    }

    /// Every answering command's canExecute: not in flight, and the viewer may answer.
    protected IObservable<bool> Ready { get; }

    protected PendingCardViewModel(PendingPermissionRequest entry, IObservable<AgentViewerAccess>? access) {
        Key = entry.Key;
        RequestId = entry.RequestId;
        RequestedAt = entry.RequestedAt;
        Disposables.Add(Busy);
        Ready = Busy.CombineLatest(_answerable, (busy, answerable) => !busy && answerable);
        _entry = entry;
        if (access is not null)
            Disposables.Add(access.Subscribe(viewer => {
                _viewer = viewer;
                Reevaluate();
            }));
        Disposables.Add(_answerable);
    }

    /// Reads the entry again under the viewer's rights; the cache changes its answerable mark in place.
    internal void Reevaluate() {
        if (IsDisposed || _viewer is not { } viewer) return;
        CanAnswer = viewer.CanAnswer(_entry);
        WaitingOn = viewer.WaitingOn(_entry);
        OffersAnswers = !viewer.WaitsAtTerminal(_entry);
        AlsoAtTerminal = viewer.AtTerminal && OffersAnswers;
        _answerable.OnNext(CanAnswer);
    }

    public void Dispose() {
        IsDisposed = true;
        Disposables.Dispose();
        GC.SuppressFinalize(this);
    }

    /// The copy a failed answer shows; null for a conclusive outcome or one that needs no card text.
    protected static string? ErrorTextFor(PermissionResolveOutcome outcome) => outcome.Kind != PermissionResolveKind.TransportFailure ? null : outcome.Error switch {
        "daemon_unreachable" => "Daemon unreachable — try again",
        "server_unreachable" => "Server unreachable — try again",
        "not_signed_in" => "Sign in to answer",
        "withdraw_unsupported" => null,
        _ => "Could not answer. Try again.",
    };
}
