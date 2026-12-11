using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// A session's or work item's title, or another line of text, with an in-place edit. A failed save keeps the draft so the user can
/// retry; the title itself only ever follows the source, apart from showing an applied rename at once.
public sealed class SessionTitleEditorViewModel : ReactiveObject, IDisposable {
    readonly Func<string, CancellationToken, Task<SessionRenameResult>> _rename;
    readonly IAppNotifier _notifier;
    readonly string _subject;
    readonly string _verb;
    readonly Func<string, string?> _normalize;
    readonly CompositeDisposable _disposables = new();
    readonly CancellationTokenSource _disposed = new();
    // Command gates go through subjects rather than this.WhenAnyValue, which needs ReactiveUI's
    // global init that only a built app primes.
    readonly BehaviorSubject<bool> _canBegin = new(false);
    readonly BehaviorSubject<bool> _canFinish = new(false);

    public string Title { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public string Draft { get; set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public bool IsEditing {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            Refresh();
        }
    }

    public bool IsSaving {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            Refresh();
        }
    }

    public bool CanRename {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            Refresh();
        }
    }

    public bool CanBeginRename => CanRename && !IsEditing;
    public bool IsInputEnabled => IsEditing && !IsSaving;
    public string InputName => $"{char.ToUpperInvariant(_subject[0])}{_subject[1..]} name";

    public ReactiveCommand<Unit, Unit> BeginEditCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    public SessionTitleEditorViewModel(
            IObservable<string> title, IObservable<bool> canRename,
            Func<string, CancellationToken, Task<SessionRenameResult>> rename, IAppNotifier notifier, string subject = "session",
            Func<string, string?>? normalize = null, string verb = "rename") {
        _rename = rename;
        _notifier = notifier;
        _subject = subject;
        _verb = verb;
        _normalize = normalize ?? RenameWire.NormalizeTitle;

        title.Subscribe(t => Title = t).DisposeWith(_disposables);
        canRename.DistinctUntilChanged().Subscribe(can => {
            CanRename = can;
            if (!can && IsEditing) Cancel();
            if (can && Volatile.Read(ref _pendingRequest) is var request and not 0
                && Interlocked.CompareExchange(ref _pendingRequest, 0, request) == request) BeginEdit();
        }).DisposeWith(_disposables);

        BeginEditCommand = ReactiveCommand.Create(BeginEdit, _canBegin).DisposeWith(_disposables);
        SaveCommand = ReactiveCommand.CreateFromTask(SaveAsync, _canFinish).DisposeWith(_disposables);
        CancelCommand = ReactiveCommand.Create(Cancel, _canFinish).DisposeWith(_disposables);
    }

    void Refresh() {
        this.RaisePropertyChanged(nameof(CanBeginRename));
        this.RaisePropertyChanged(nameof(IsInputEnabled));
        _canBegin.OnNext(CanRename && !IsEditing);
        _canFinish.OnNext(IsEditing && !IsSaving);
    }

    public const string CannotRenameCopy = "This session can't be renamed right now";

    // The id of the request waiting for eligibility, 0 for none. Eligibility and the expiry timer, which fires off
    // the UI thread, each act only on a request they consume themselves.
    long _pendingRequest;
    long _lastRequest;
    // Holds an expiry's claim and notice together against disposal, so no notice starts after teardown.
    readonly Lock _expiryGate = new();
    bool _retired;
    readonly SerialDisposable _requestExpiry = new();

    /// Begins the edit now, or once the session turns out renamable within <paramref name="within"/>: a
    /// workspace opened for the rename reads its eligibility after it is built. A request that outlives
    /// the window is dropped with a notice, so a later reconnect never opens the editor unasked.
    public void RequestEdit(TimeProvider time, TimeSpan within) {
        if (CanRename) {
            BeginEdit();
            return;
        }
        var request = Interlocked.Increment(ref _lastRequest);
        Volatile.Write(ref _pendingRequest, request);
        _requestExpiry.Disposable = time.CreateTimer(_ => {
            lock (_expiryGate) {
                if (!_retired && Interlocked.CompareExchange(ref _pendingRequest, 0, request) == request) _notifier.Notify(CannotRenameCopy);
            }
        }, null, within, Timeout.InfiniteTimeSpan);
    }

    void DropRequest() {
        Interlocked.Exchange(ref _pendingRequest, 0);
        _requestExpiry.Disposable = null;
    }

    void BeginEdit() {
        if (!CanRename || IsEditing) return;
        DropRequest();
        Draft = Title;
        IsEditing = true;
    }

    void Cancel() {
        DropRequest();
        Draft = Title;
        IsEditing = false;
    }

    async Task SaveAsync() {
        if (!IsEditing || IsSaving) return;
        var normalized = _normalize(Draft);
        if (normalized is null || string.Equals(normalized, Title, StringComparison.Ordinal)) {
            Cancel();
            return;
        }

        IsSaving = true;
        SessionRenameResult result;
        try {
            result = await _rename(normalized, _disposed.Token);
        } catch (OperationCanceledException) when (_disposed.IsCancellationRequested) {
            return;
        } catch (Exception) {
            result = new SessionRenameResult(false, null, null);
        } finally {
            IsSaving = false;
        }

        if (result.Applied) {
            Title = result.Title is { Length: > 0 } shown ? shown : normalized;
            Draft = Title;
            IsEditing = false;
            return;
        }
        _notifier.Notify(FailureCopy(result.Reason, _subject, _verb));
    }

    internal static string FailureCopy(string? reason, string subject, string verb = "rename") => reason switch {
        SessionRenameReasons.NotOwned => $"You can't {verb} a {subject} you don't own",
        SessionRenameReasons.Refused => "The server kept a newer title",
        SessionRenameReasons.Transport or SessionRenameReasons.Unauthenticated or SessionRenameReasons.ServerError
            => $"Couldn't {verb} the {subject}. Check your connection and try again",
        _ => $"Couldn't {verb} the {subject}",
    };

    public void Dispose() {
        lock (_expiryGate) _retired = true;
        DropRequest();
        _requestExpiry.Dispose();
        _disposed.Cancel();
        _disposables.Dispose();
        _disposed.Dispose();
    }
}
