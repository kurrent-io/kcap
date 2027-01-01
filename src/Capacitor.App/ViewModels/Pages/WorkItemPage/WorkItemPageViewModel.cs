using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.NextWork;
using Capacitor.Remote.Models;
using Lucide.Avalonia;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed partial class WorkItemPageViewModel : ReactiveObject, IPage {
    readonly IWorkItemPageApi _api;
    readonly IAgentDirectory _directory;
    readonly TimeProvider _time;
    readonly Action<string>? _openSession;
    readonly Action<string>? _openUrl;
    readonly Func<string, string, PageViewerViewModel?>? _viewPage;
    readonly WorkItemPagePendingChanges _pending = new();
    readonly Subject<Unit> _rereads = new();
    readonly CompositeDisposable _disposables = new();
    WorkItemPartsDto? _read;
    IReadOnlySet<string> _agentsNeedingYou = FrozenSet<string>.Empty;

    public WorkItemPageViewModel(string workItemId, IWorkItemPageApi api, IAgentDirectory directory, TimeProvider time,
            ISet<string> flipped, IObservable<IReadOnlySet<string>>? needsYou = null, IObservable<Unit>? changed = null,
            Action<string>? openSession = null, Action<string>? openUrl = null,
            Func<string, string, PageViewerViewModel?>? viewPage = null, HomeViewModel? launcher = null) {
        WorkItemId = workItemId;
        _api = api;
        _directory = directory;
        _time = time;
        _openSession = openSession;
        _openUrl = openUrl;
        _viewPage = viewPage;
        Preferences = new WorkItemPagePreferences(flipped);
        Layout = Preferences.Layout;
        _disposables.Add(_rereads);

        _launcher = launcher;

        ShowListCommand = ReactiveCommand.Create(() => Show(WorkItemPageLayout.List)).DisposeWith(_disposables);
        ShowTreeCommand = ReactiveCommand.Create(() => Show(WorkItemPageLayout.Tree)).DisposeWith(_disposables);
        ShowInListCommand = ReactiveCommand.Create<WorkItemPagePart>(ShowInList).DisposeWith(_disposables);
        OpenSessionCommand = ReactiveCommand.Create<WorkItemPageSession>(OpenSession).DisposeWith(_disposables);
        OpenLinkCommand = ReactiveCommand.Create<WorkItemPageLink>(OpenLink).DisposeWith(_disposables);
        OpenPageCommand = ReactiveCommand.Create<WorkItemPublishedPage>(OpenPage).DisposeWith(_disposables);
        ClosePageCommand = ReactiveCommand.Create(ClosePage).DisposeWith(_disposables);
        ComposeCommand = ReactiveCommand.Create<WorkStatus>(Compose).DisposeWith(_disposables);
        AddPartCommand = ReactiveCommand.Create(AddPart, CanAddPart()).DisposeWith(_disposables);
        MakePartCommand = ReactiveCommand.CreateFromTask<WorkItemPageLooseEnd>(MakePartAsync).DisposeWith(_disposables);
        ConfirmDropCommand = ReactiveCommand.Create(ConfirmDrop).DisposeWith(_disposables);
        CancelDropCommand = ReactiveCommand.Create(EndDropPrompt).DisposeWith(_disposables);
        ResizeCommand = ReactiveCommand.Create(Resize).DisposeWith(_disposables);
        NewChatCommand = ReactiveCommand.Create(() => NewChat?.Invoke()).DisposeWith(_disposables);

        var notifier = new AppNotifier();
        notifier.Messages.Subscribe(notice => Message = notice.Text).DisposeWith(_disposables);
        TitleEditor = CreateTitleEditor(notifier);
        GoalEditor = CreateGoalEditor(notifier);

        // Readiness can land after the page opens; the rail's start action already follows it.
        if (launcher?.NextWork is { } band) band.WhenAnyValue(x => x.ServesLaunches).Subscribe(ServeLaunches).DisposeWith(_disposables);
        FollowReads(changed);
        FollowAgentsNeedingYou(needsYou);
    }

    readonly HomeViewModel? _launcher;

    void ServeLaunches(bool serves) {
        if (serves == CanStartSession) return;
        CanStartSession = serves;
        Launcher = serves ? _launcher : null;
        RaiseModesChanged();
        if (_read is null) return;
        Rebuild();
        AimComposer();
    }

    public string WorkItemId { get; }
    internal WorkItemPagePreferences Preferences { get; }
    internal WorkItemPartRowState PartRows { get; } = new();
    public PageKey Key => new PageKey.WorkItem(WorkItemId);

    public string Title { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public string? Goal { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public SessionTitleEditorViewModel TitleEditor { get; }

    public SessionTitleEditorViewModel GoalEditor { get; }

    public double ProgressSweep { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public WorkStatus Status {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(StatusLabel));
            this.RaisePropertyChanged(nameof(StatusIcon));
        }
    } = WorkStatus.Open;

    public string StatusLabel => Status.Label();
    public LucideIconKind StatusIcon => Status.Icon();

    public bool HasSlices { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public bool ShowsNoSlices { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public bool ShowsNoLinks { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public string SlicesDoneText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public string ProgressText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public bool IsLoading { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = true;

    public string? Message { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public ReadOnlyCollection<WorkItemPageGroup> Groups { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = ReadOnlyCollection<WorkItemPageGroup>.Empty;

    public ReadOnlyCollection<WorkItemPageGroup> StatusGroups { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = ReadOnlyCollection<WorkItemPageGroup>.Empty;

    /// Null when there are none.
    public WorkItemPageGroup? LooseEnds { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// The sessions on the work item but in no slice; null when there are none.
    public WorkItemPageGroup? OtherSessions { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public WorkItemPageCappedList<WorkItemPageLink> ShownLinks { get; } = new();
    public WorkItemPageCappedList<WorkItemPublishedPage> ShownPages { get; } = new();

    public WorkItemPageTree Tree { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = WorkItemPageTree.Empty;

    public WorkItemPageLayout Layout {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsList));
            this.RaisePropertyChanged(nameof(IsTree));
        }
    }

    public bool IsList => Layout == WorkItemPageLayout.List;
    public bool IsTree => Layout == WorkItemPageLayout.Tree;

    public ReactiveCommand<Unit, Unit> ShowListCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowTreeCommand { get; }
    public ReactiveCommand<WorkItemPagePart, Unit> ShowInListCommand { get; }
    public ReactiveCommand<WorkItemPageSession, Unit> OpenSessionCommand { get; }

    bool IsDisposed => _disposables.IsDisposed;

    public void Dispose() {
        ReleasePick();
        ClosePage();
        _disposables.Dispose();
    }

    void FollowReads(IObservable<Unit>? changed) {
        var reads = (changed ?? Observable.Never<Unit>())
            .Merge(_rereads)
            .StartWith(Unit.Default)
            .Select(_ => Observable.FromAsync(ct => _api.ReadAsync(WorkItemId, ct)).Catch(Observable.Return<WorkItemPartsDto?>(null)));
        Observable.Switch(reads)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(OnRead)
            .DisposeWith(_disposables);
    }

    void FollowAgentsNeedingYou(IObservable<IReadOnlySet<string>>? needsYou) =>
        needsYou?.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(agents => {
                _agentsNeedingYou = agents;
                Rebuild();
            })
            .DisposeWith(_disposables);

    const string LoadFailed = "Couldn't load this work item";

    void OnRead(WorkItemPartsDto? read) {
        if (read is null) {
            IsLoading = false;
            if (_read is null) Message = LoadFailed;
            return;
        }
        var isFirst = _read is null;
        _read = read;
        if (Message == LoadFailed) Message = null;
        Rebuild();
        IsLoading = false;
        if (isFirst) AimComposer();
    }

    void Show(WorkItemPageLayout layout) {
        Layout = layout;
        Preferences.Layout = layout;
    }

    void ShowInList(WorkItemPagePart part) {
        Show(WorkItemPageLayout.List);
        Preferences.ExpandStatusGroup(part.Status);
        PartRows.ExpandWhenShown(part.Id);
        PartRows.RevealWhenShown(part.Id);
        Rebuild();
    }

    void OpenSession(WorkItemPageSession session) => _openSession?.Invoke(session.SessionId);

    SessionTitleEditorViewModel CreateTitleEditor(IAppNotifier notifier) => new SessionTitleEditorViewModel(
            this.WhenAnyValue(x => x.Title), Observable.Return(true),
            (title, _) => SaveAsync(() => _api.RenameAsync(WorkItemId, title, CancellationToken.None), () => Title = title, title),
            notifier, "work item")
        .DisposeWith(_disposables);

    SessionTitleEditorViewModel CreateGoalEditor(IAppNotifier notifier) => new SessionTitleEditorViewModel(
            this.WhenAnyValue(x => x.Goal, goal => goal ?? ""), Observable.Return(true),
            (goal, _) => SaveAsync(() => _api.SetGoalAsync(WorkItemId, NullIfEmpty(goal), CancellationToken.None), () => Goal = NullIfEmpty(goal), goal),
            notifier, "goal", draft => draft.Trim(), "save")
        .DisposeWith(_disposables);

    static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    bool _expandRequested;

    public bool IsDocked {
        get;
        set {
            var undocked = field && !value;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseModesChanged();
            if (undocked) AimComposer();
        }
    }

    public string? MainChat {
        get;
        set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseModesChanged();
        }
    }

    public bool IsStarting => !IsDocked && !_expandRequested && MainChat is null && CanStartSession;
    public bool IsCompact => IsDocked || IsStarting;
    public bool ShowsComposer => CanStartSession && !IsCompact;
    public bool Expands => !_expandRequested;
    public bool CanResize => MainChat is not null || CanStartSession;
    public string ResizeLabel => Expands ? "Expand" : "Minimize";

    public Action<bool>? Dock { get; set; }
    public Action? NewChat { get; set; }
    public ReactiveCommand<Unit, Unit> NewChatCommand { get; }
    public ReactiveCommand<Unit, Unit> ResizeCommand { get; }

    void Resize() {
        _expandRequested = Expands;
        if (_expandRequested) Dock?.Invoke(false);
        else if (MainChat is not null) Dock?.Invoke(true);
        RaiseModesChanged();
        if (MainChat is null) AimComposer();
    }

    void RaiseModesChanged() {
        this.RaisePropertyChanged(nameof(IsStarting));
        this.RaisePropertyChanged(nameof(IsCompact));
        this.RaisePropertyChanged(nameof(ShowsComposer));
        this.RaisePropertyChanged(nameof(Expands));
        this.RaisePropertyChanged(nameof(ResizeLabel));
        this.RaisePropertyChanged(nameof(CanResize));
    }

    NextWork.NextWorkFill? _picked;

    public HomeViewModel? Launcher { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public bool CanStartSession { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public Func<string, string, Task>? StartInLauncher { get; set; }

    public string OwnSourceKey => NextWorkLaneLogic.WorkItemPrefix + WorkItemId;

    public string OwnChatKey => NextWorkLaneLogic.WorkItemChatPrefix + WorkItemId;

    bool AimsComposer => CanStartSession && !IsDocked;

    void AimComposer() {
        if (_read is null || !AimsComposer) return;
        _ = IsStarting ? PickChatAsync() : PickAsync(WorkItemId, Title);
    }

    async Task PickChatAsync() {
        await Launcher!.FillFromNextWorkAsync(new(OwnChatKey, "Main chat", "", null, true, null, QuestionChatContext()));
        Picked(OwnChatKey);
    }

    string QuestionChatContext() =>
        $"Answer my questions about kcap work item {WorkItemId}. Read it with the list_work tool first, and "
        + "again whenever a question needs fresh detail. This session is not part of the work item: don't attach it to "
        + "this or any other work item.";

    async Task PickAsync(string workItemId, string title) {
        if (IsDocked && StartInLauncher is { } start) {
            await start(workItemId, title);
            return;
        }
        await Launcher!.NextWork!.PickWorkItemAsync(workItemId, title);
        Picked(NextWorkLaneLogic.WorkItemPrefix + workItemId);
    }

    // The fill itself, not its key: a newer pick of the same item belongs to whoever made it.
    void Picked(string key) {
        if (_launcher?.NextWorkSource is { } fill && fill.Key == key) _picked = fill;
        if (IsDisposed) ReleasePick();
    }

    void ReleasePick() {
        if (_picked is not null && ReferenceEquals(_launcher?.NextWorkSource, _picked)) _launcher!.ClearNextWorkSource();
    }
}
