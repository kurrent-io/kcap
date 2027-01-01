using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.PullRequests;
using DynamicData;
using DynamicData.Binding;
using Lucide.Avalonia;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The session rail's root: groups → sessions over directory.Rows, grouped and sorted the user's way.
/// Ctor-scoped and disposable like HomeViewModel — the tree must be live from construction.
/// ONE ObserveOn at the top of the pipeline: nested group caches are mutated by this outer
/// pipeline, so every inner Connect() below already fires on the UI thread.
public sealed class SessionRailViewModel : ReactiveObject, IDisposable {
    public const string ScopeLockedTip = "Local version only stores your sessions. Upgrade to work with your team.";

    readonly CompositeDisposable _disposables = new();
    readonly IAgentDirectory _directory;
    readonly IServerSessionsService? _sessions;
    readonly Action<RailPreferences>? _persist;
    readonly TimeProvider _time;
    const int MaxArrivals = 2;
    static readonly TimeSpan StartedWithin = TimeSpan.FromMinutes(1);
    static readonly TimeSpan ArrivalWindow = TimeSpan.FromSeconds(2);
    readonly Dictionary<string, DateTimeOffset> _arrivals = new(StringComparer.Ordinal);
    readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    // Keep the user's folds when the directory empties/re-forms a group during refresh.
    HashSet<string> _collapsed;
    // Session ids and work item keys removed from the rail.
    HashSet<string> _removed;
    // The sessions of a removed work item, which leave the rail with it.
    FrozenSet<string> _hiddenByWorkItem = FrozenSet<string>.Empty;
    IReadOnlySet<string> _viewerIds = FrozenSet<string>.Empty;
    readonly Action? _closeWorkspace;
    readonly IReadOnlyList<RailAction> _actions;
    readonly Func<string, string, Task<bool>>? _fileSession;
    readonly Func<string, string, Task<bool>>? _unfileSession;
    // Drops shown ahead of the server: session id → the work item it was dropped on, null when dropped out. Each holds
    // until a read agrees or the server refuses it.
    readonly Dictionary<string, string?> _dropped = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _dropNumbers = new(StringComparer.Ordinal);
    int _drops;
    // A session dropped out → the work item it left: only a read listing that work item can say it is out.
    readonly Dictionary<string, string> _unfiledFrom = new(StringComparer.Ordinal);
    readonly Dictionary<string, (string? WorkItem, string? Left)> _acceptedDrops = new(StringComparer.Ordinal);
    // Renames shown ahead of the server: work item id → its new title, until a read agrees.
    readonly Dictionary<string, string> _retitled = new(StringComparer.Ordinal);
    readonly Func<AgentRow, string, CancellationToken, Task<SessionRenameResult>>? _renameSession;
    readonly Func<string, string, Task<bool>>? _renameWorkItem;
    readonly Action<string>? _openWorkItem;
    readonly Func<string, string, Task<string?>>? _createWorkItem;
    readonly Func<string, string, string?, Task<string?>>? _createProjectWorkItem;
    SessionTitleEditorViewModel? _renaming;
    Action? _endRename;
    readonly IAppNotifier? _notifier;
    readonly BehaviorSubject<IReadOnlySet<string>> _marked = new(FrozenSet<string>.Empty);
    string? _markAnchor;
    bool _applying;

    // The selection is fed to the nested VMs via subjects, not this.WhenAnyValue: that
    // call routes through ReactiveUI's ObservableForProperty/RxAppBuilder global init, which is
    // only reliably primed when some other test has already pumped the headless dispatcher
    // first — AvaloniaSession.cs documents the MainThreadScheduler initialization race.
    readonly BehaviorSubject<string?> _selectedSessionKeyChanges = new(null);
    readonly BehaviorSubject<string?> _selectedWorkItemChanges = new(null);
    readonly BehaviorSubject<string?> _openSessionKeyChanges = new(null);
    readonly BehaviorSubject<string?> _frontSessionKeyChanges = new(null);
    readonly BehaviorSubject<Func<AgentRow, bool>> _workItemRowFilter;
    readonly BehaviorSubject<Func<AgentRow, bool>> _stateFilter;
    readonly BehaviorSubject<RailState> _stateChanges;
    HashSet<string> _hiddenHarnesses;
    readonly Subject<Unit> _regroup = new();
    readonly BehaviorSubject<IComparer<RailSessionViewModel>> _rowComparer;
    readonly BehaviorSubject<IComparer<RailGroupViewModel>> _groupComparer;
    readonly BehaviorSubject<IComparer<RailGroupViewModel>> _workItemComparer;
    readonly BehaviorSubject<RailGrouping> _groupingChanges;
    readonly BehaviorSubject<RailSort> _sortChanges;
    readonly BehaviorSubject<RailProject?> _projectChanges;
    readonly SourceCache<RailWorkItem, string> _workItems = new(item => WorkItemKey(item.Id));
    // Session id to the work item it sits in, for the work items shown.
    readonly BehaviorSubject<IReadOnlyDictionary<string, string>> _workItemOf = new(FrozenDictionary<string, string>.Empty);
    // Work item rows start folded; the ones opened stay open for the life of the app.
    readonly HashSet<string> _openWorkItems = new(StringComparer.Ordinal);
    readonly HashSet<string> _unreadKeys = new(StringComparer.Ordinal);
    // The last read of a project's open work items, in the server's order.
    IReadOnlyList<RailWorkItem> _read = [];
    string? _readProject;
    // The picked project's read while the list still shows the previous one, taken up when it switches.
    (string Project, RailWorkItems Read)? _nextRead;
    IReadOnlyList<string> _workItemOrder = [];
    bool _workItemsOffered;
    DateOnly _today;

    string? _openSessionKey;
    string? _openWorkItemId;
    int _opening;
    readonly Action<Action> _afterPaint;

    /// What the window has open; the rail selects the front one, a work item's page over a session.
    public string? OpenSessionKey {
        get => _openSessionKey;
        set {
            if (_disposables.IsDisposed) return;
            this.RaiseAndSetIfChanged(ref _openSessionKey, value);
            _openSessionKeyChanges.OnNext(value);
            ShowOpen();
            Refilter();
            _sessions?.Keep(value is not null && value.StartsWith("server:", StringComparison.Ordinal) ? value["server:".Length..] : null);
        }
    }

    public string? OpenWorkItemId {
        get => _openWorkItemId;
        set {
            if (_disposables.IsDisposed) return;
            if (value is not null && value != _openWorkItemId) _opening++;
            this.RaiseAndSetIfChanged(ref _openWorkItemId, value);
            ShowOpen();
        }
    }

    void ShowOpen() {
        var front = _openWorkItemId is null ? _openSessionKey : null;
        ShowSelected(front, _openWorkItemId);
        _frontSessionKeyChanges.OnNext(front);
    }

    void ShowSelected(string? sessionKey, string? workItemId) {
        _selectedSessionKeyChanges.OnNext(sessionKey);
        _selectedWorkItemChanges.OnNext(workItemId);
    }

    // A dispatcher priority is not enough: the frame is held back while the previous one is still drawing.
    static void PostAfterPaint(Action job) =>
        (Compositor.TryGetDefaultCompositor()?.RequestCommitAsync() ?? Task.CompletedTask)
            .ContinueWith(_ => Dispatcher.UIThread.Post(job), TaskScheduler.Default);

    Action<string> SelectingFirst(string keyPrefix, Action<string> open) => id => {
        if (_disposables.IsDisposed) return;
        var opening = ++_opening;
        ShowSelected(keyPrefix + id, null);
        _afterPaint(() => {
            if (opening != _opening || _disposables.IsDisposed) return;
            open(id);
            ShowOpen();
        });
    };

    RailScope _scope;
    // Kept apart from the other projects' choice: Mine can leave a project the viewer has not joined empty, so there the
    // list starts on everyone's.
    RailScope _unjoinedScope;
    /// Whose sessions the list holds, in the picked project.
    public RailScope Scope {
        get => IsScopeLocked ? RailScope.Mine : IsUnjoined ? _unjoinedScope : _scope;
        set {
            if (_disposables.IsDisposed || IsScopeLocked || Scope == value) return;
            if (IsUnjoined) _unjoinedScope = value;
            else _scope = value;
            RaiseScope();
            SwitchList();
            Persist();
        }
    }

    public bool IsMine => Scope == RailScope.Mine;
    public bool IsTeam => Scope == RailScope.Team;
    /// The local edition holds only the owner's sessions, so Team has nothing to show.
    public bool IsScopeLocked { get; }
    public bool CanChangeScope => !IsScopeLocked;
    public string? ScopeTip => IsScopeLocked ? ScopeLockedTip : null;

    bool IsUnjoined => _project is { Joined: false };
    RailScope DefaultScope => !IsScopeLocked && IsUnjoined ? RailPreferences.Default.UnjoinedScope : RailPreferences.Default.Scope;

    public bool IsScopeFiltered => Scope != DefaultScope;
    public string ScopeFilterTip => IsMine ? "Showing only your sessions · click for Team" : "Showing team sessions · click for Mine";

    void RaiseScope() {
        this.RaisePropertyChanged(nameof(Scope));
        this.RaisePropertyChanged(nameof(IsMine));
        this.RaisePropertyChanged(nameof(IsTeam));
        this.RaisePropertyChanged(nameof(IsScopeFiltered));
        this.RaisePropertyChanged(nameof(ScopeFilterTip));
        RaiseFilters();
        RaiseEmpty();
    }

    RailState _state;
    public RailState State {
        get => _state;
        set {
            if (_disposables.IsDisposed) return;
            if (_state == value) return;
            this.RaiseAndSetIfChanged(ref _state, value);
            this.RaisePropertyChanged(nameof(IsAll));
            this.RaisePropertyChanged(nameof(IsLive));
            this.RaisePropertyChanged(nameof(IsEnded));
            Refilter();
            _stateChanges.OnNext(value);
            RaiseFilters();
            RaiseEmpty();
            Persist();
        }
    }

    public bool IsAll => _state == RailState.All;
    public bool IsLive => _state == RailState.Live;
    public bool IsEnded => _state == RailState.Ended;

    RailGrouping _grouping;
    /// How the sessions outside work items are grouped.
    public RailGrouping Grouping {
        get => _grouping;
        set {
            if (_disposables.IsDisposed) return;
            value = Readable(value);
            if (_grouping == value) return;
            this.RaiseAndSetIfChanged(ref _grouping, value);
            this.RaisePropertyChanged(nameof(IsGroupedByRepository));
            this.RaisePropertyChanged(nameof(IsGroupedByDate));
            this.RaisePropertyChanged(nameof(IsGroupedByStatus));
            this.RaisePropertyChanged(nameof(IsGroupedByNone));
            RaiseFilters();
            _groupComparer.OnNext(GroupComparer(value, Sort, Descending));
            _groupingChanges.OnNext(value);
            _regroup.OnNext(Unit.Default);
            Persist();
        }
    }

    static RailGrouping Readable(RailGrouping stored) => stored == RailGrouping.WorkItem ? RailGrouping.Repository : stored;

    /// The work items section shows once a project is picked on a server with work items version 2.
    public bool OffersWorkItem => _shownProject is not null && _workItemsOffered;
    public bool ShowsWorkItems => OffersWorkItem && _workItemGroupsSource.Count > 0;
    public bool ShowsViewAllWorkItems => ShowsWorkItems && _workItemsNotShown;
    bool _workItemsNotShown;
    public bool OffersCreateWorkItem => OffersWorkItem && _createProjectWorkItem is not null && _shownProject is { Joined: true };

    string _newWorkItemTitle = "";
    public string NewWorkItemTitle { get => _newWorkItemTitle; set => this.RaiseAndSetIfChanged(ref _newWorkItemTitle, value); }
    string? _newWorkItemDirectory;
    /// Where the new work item's main chat starts; null leaves the launcher's repository as it is.
    public string? NewWorkItemDirectory { get => _newWorkItemDirectory; set => this.RaiseAndSetIfChanged(ref _newWorkItemDirectory, value); }

    public bool IsGroupedByRepository => _grouping == RailGrouping.Repository;
    public bool IsGroupedByDate => _grouping == RailGrouping.Date;
    public bool IsGroupedByStatus => _grouping == RailGrouping.Status;
    public bool IsGroupedByNone => _grouping == RailGrouping.None;

    RailSort _sort;
    public RailSort Sort {
        get => _sort;
        set {
            if (_disposables.IsDisposed) return;
            if (_sort == value) return;
            this.RaiseAndSetIfChanged(ref _sort, value);
            this.RaisePropertyChanged(nameof(IsSortedByLastUpdated));
            this.RaisePropertyChanged(nameof(IsSortedByCreated));
            this.RaisePropertyChanged(nameof(IsSortedByTitle));
            this.RaisePropertyChanged(nameof(IsSortedByNeedsYou));
            _rowComparer.OnNext(RowComparer(value, Descending));
            _groupComparer.OnNext(GroupComparer(Grouping, value, Descending));
            _sortChanges.OnNext(value);
            RaiseFilters();
            Persist();
        }
    }

    public bool IsSortedByLastUpdated => _sort == RailSort.LastUpdated;
    public bool IsSortedByCreated => _sort == RailSort.Created;
    public bool IsSortedByTitle => _sort == RailSort.Title;
    public bool IsSortedByNeedsYou => _sort == RailSort.NeedsYou;

    bool _descending;
    public bool Descending {
        get => _descending;
        set {
            if (_disposables.IsDisposed) return;
            if (_descending == value) return;
            this.RaiseAndSetIfChanged(ref _descending, value);
            this.RaisePropertyChanged(nameof(DirectionLabel));
            _rowComparer.OnNext(RowComparer(Sort, value));
            _groupComparer.OnNext(GroupComparer(Grouping, Sort, value));
            RaiseFilters();
            Persist();
        }
    }

    public string DirectionLabel => _descending ? "Descending" : "Ascending";

    public const string AllProjectsLabel = "All projects";

    RailProject? _project;
    /// Null shows every session.
    public RailProject? Project {
        get => _project;
        set {
            if (_disposables.IsDisposed) return;
            if (Equals(_project, value)) return;
            var (wasProject, wasScope) = (_project?.Id, Scope);
            this.RaiseAndSetIfChanged(ref _project, value);
            this.RaisePropertyChanged(nameof(ProjectLabel));
            this.RaisePropertyChanged(nameof(ProjectInitial));
            this.RaisePropertyChanged(nameof(IsAllProjects));
            ProjectOptions = Options(_projects, value, _working);
            RaiseScope();
            _projectChanges.OnNext(value);
            // A project list read again can rename the picked project or change its repositories: the same list, so no new read.
            if (wasProject != value?.Id || wasScope != Scope) SwitchList();
            else if (!IsSwitching) ShowList();
            Persist();
        }
    }

    /// The project and scope the list was built for: the previous ones until the picked listing's sessions land,
    /// so it changes once instead of emptying and refilling.
    RailProject? _shownProject;
    RailScope _shownScope;
    readonly SerialDisposable _showListFallback = new();
    static readonly TimeSpan ShowListFallbackAfter = TimeSpan.FromSeconds(5);

    /// True from picking a project or scope until its sessions land; until then the list answers for neither.
    public bool IsSwitching { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// Raised before the list changes project, which lands over several posted passes.
    public event Action? ProjectShowing;

    void SwitchList() {
        if (_sessions is null) {
            ShowList();
            return;
        }
        IsSwitching = true;
        // A read the server keeps refusing still shows the list, from what is already there.
        _showListFallback.Disposable = Observable.FromAsync(ct => Task.Delay(ShowListFallbackAfter, _time, ct))
            .ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(_ => ShowList());
        _sessions.List(_project?.Id, Scope);
    }

    void ShowList() {
        _showListFallback.Disposable = null;
        if (_disposables.IsDisposed) return;
        var projectChanged = !Equals(_shownProject, _project);
        var scopeChanged = _shownScope != Scope;
        if (projectChanged || scopeChanged) {
            if (projectChanged) ProjectShowing?.Invoke();
            _shownProject = _project;
            _shownScope = Scope;
            Refilter();
            if (projectChanged && _nextRead is { } next && next.Project == _shownProject?.Id) AdoptRead(next.Project, next.Read);
            else ApplyWorkItems();
            if (projectChanged) _nextRead = null;
            RaiseEmpty();
        }
        IsSwitching = false;
    }

    void AdoptRead(string project, RailWorkItems read) {
        _workItemsOffered = read.Available;
        _readProject = project;
        _read = read.Items;
        foreach (var item in _read)
            if (_retitled.GetValueOrDefault(item.Id) == item.Title) _retitled.Remove(item.Id);
        foreach (var drop in _dropped.Where(drop => drop.Value is { } workItem
                     ? workItem == _read.FirstOrDefault(item => item.PartBySession.ContainsKey(drop.Key))?.Id
                     : _unfiledFrom.GetValueOrDefault(drop.Key) is { } left && _read.Any(item => item.Id == left)
                         && !_read.Any(item => item.PartBySession.ContainsKey(drop.Key))).ToList()) {
            _dropped.Remove(drop.Key);
            _unfiledFrom.Remove(drop.Key);
        }
        ApplyWorkItems();
    }

    public string ProjectLabel => _project?.Name ?? AllProjectsLabel;
    public string? ProjectInitial => _project?.Initial;
    public bool IsAllProjects => _project is null;

    IReadOnlyList<RailProject>? _projects;

    IReadOnlyList<RailProjectOption> _projectOptions = [];
    public IReadOnlyList<RailProjectOption> ProjectOptions {
        get => _projectOptions;
        private set {
            this.RaiseAndSetIfChanged(ref _projectOptions, value);
            this.RaisePropertyChanged(nameof(HasProjects));
            this.RaisePropertyChanged(nameof(HasRunningElsewhere));
            RaiseProjectMenu();
        }
    }

    public bool HasProjects => _projectOptions.Count > 0;

    const int ProjectsBeforeSearch = 8;
    public bool OffersProjectSearch => _projectOptions.Count > ProjectsBeforeSearch;

    string _projectSearch = "";
    public string ProjectSearch {
        get => _projectSearch;
        set {
            this.RaiseAndSetIfChanged(ref _projectSearch, value);
            RaiseProjectMenu();
        }
    }

    public IReadOnlyList<RailProjectOption> JoinedProjectOptions => [.. _projectOptions.Where(o => o.Project.Joined && IsSearched(o))];
    public IReadOnlyList<RailProjectOption> OtherProjectOptions => [.. _projectOptions.Where(o => !o.Project.Joined && IsSearched(o))];
    /// The heading over the others needs the viewer's own above it to mean anything.
    public bool SplitsProjects => JoinedProjectOptions.Count > 0 && OtherProjectOptions.Count > 0;

    /// Why the menu lists no project; null while it lists one, or before a read has said.
    public string? ProjectMenuNote => _projects switch {
        null => null,
        [] => "No projects on this server",
        _ => _projectOptions.Any(IsSearched) ? null : "No projects match",
    };

    bool IsSearched(RailProjectOption option) =>
        !OffersProjectSearch || string.IsNullOrWhiteSpace(_projectSearch)
        || option.Project.Name.Contains(_projectSearch.Trim(), StringComparison.OrdinalIgnoreCase);

    void RaiseProjectMenu() {
        this.RaisePropertyChanged(nameof(OffersProjectSearch));
        this.RaisePropertyChanged(nameof(JoinedProjectOptions));
        this.RaisePropertyChanged(nameof(OtherProjectOptions));
        this.RaisePropertyChanged(nameof(SplitsProjects));
        this.RaisePropertyChanged(nameof(ProjectMenuNote));
    }

    /// A session is working in a project the rail is not showing.
    public bool HasRunningElsewhere => _project is not null && _projectOptions.Any(o => o is { HasRunning: true, IsCurrent: false, Project.Joined: true });

    // Rows whose status chip says Working, in any project.
    IReadOnlyList<AgentRow> _working = [];

    /// Every harness the filter offers, in the registry's order.
    public IReadOnlyList<RailHarnessOption> Harnesses { get; }

    /// True with every harness shown, false with none, null in between.
    public bool? AllHarnessesChecked =>
        _hiddenHarnesses.Count == 0 ? true : _hiddenHarnesses.Count >= Harnesses.Count ? false : null;

    public bool IsHarnessNarrowed => _hiddenHarnesses.Count > 0;

    /// What the filter shows: every harness, the one, or how many.
    public string HarnessLabel {
        get {
            var shown = Harnesses.Count - _hiddenHarnesses.Count;
            return shown == Harnesses.Count ? "All harnesses" : shown == 0 ? "No harnesses" : shown == 1 ? Harnesses.First(IsShown).Label
                : $"{shown} harnesses";
        }
    }

    /// The one harness shown, whose mark goes beside its name; null otherwise.
    public string? HarnessMark =>
        Harnesses.Count - _hiddenHarnesses.Count == 1 ? Harnesses.First(IsShown).Vendor : null;

    public bool HasHarnessMark => HarnessMark is not null;

    public string HarnessTip => !IsHarnessNarrowed ? "Filter by harness"
        : _hiddenHarnesses.Count == Harnesses.Count ? "Harness: none"
        : "Harness: " + string.Join(", ", Harnesses.Where(IsShown).Select(h => h.Label));

    public void SetAllHarnessesShown(bool shown) =>
        SetHiddenHarnesses(shown ? [] : Harnesses.Select(h => h.Vendor));

    /// The All row's click: from all shown it hides every harness, from any other state it shows them all.
    public void ToggleAllHarnesses() => SetAllHarnessesShown(AllHarnessesChecked != true);

    void ShowOnlyHarness(string vendor) => SetHiddenHarnesses(Harnesses.Select(h => h.Vendor).Where(v => v != vendor));

    bool IsShown(RailHarnessOption option) => !_hiddenHarnesses.Contains(option.Vendor);

    void SetHarnessShown(string vendor, bool shown) =>
        SetHiddenHarnesses(shown ? _hiddenHarnesses.Where(v => !string.Equals(v, vendor, StringComparison.OrdinalIgnoreCase))
            : _hiddenHarnesses.Append(vendor));

    void SetHiddenHarnesses(IEnumerable<string> hidden) {
        if (_disposables.IsDisposed) return;
        var next = KnownHarnesses(hidden);
        if (next.SetEquals(_hiddenHarnesses)) return;
        _hiddenHarnesses = next;
        foreach (var option in Harnesses) option.Sync(IsShown(option));
        this.RaisePropertyChanged(nameof(AllHarnessesChecked));
        this.RaisePropertyChanged(nameof(IsHarnessNarrowed));
        this.RaisePropertyChanged(nameof(HarnessLabel));
        this.RaisePropertyChanged(nameof(HarnessMark));
        this.RaisePropertyChanged(nameof(HasHarnessMark));
        this.RaisePropertyChanged(nameof(HarnessTip));
        Refilter();
        RaiseFilters();
        RaiseEmpty();
        Persist();
    }

    // Keyed by option: a stored member token hides its whole option, so a set saved with "grok" or "cursor"
    // alone still hides Cursor/Grok Build. A vendor this build does not offer is dropped: it could never be
    // shown again from the list.
    HashSet<string> KnownHarnesses(IEnumerable<string>? vendors) {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vendor in vendors ?? []) {
            if (Harnesses.FirstOrDefault(h => h.Vendors.Contains(vendor, StringComparer.OrdinalIgnoreCase)) is { } option)
                known.Add(option.Vendor);
        }
        return known;
    }

    /// True when any control differs from the defaults, or sessions are removed, however the panel is collapsed.
    public bool FiltersDiffer => CanResetFilters || HasRemoved;

    /// True when Reset has something to put back; it leaves removed sessions removed.
    public bool CanResetFilters {
        get {
            var defaults = RailPreferences.Default;
            return IsScopeFiltered || _state != defaults.State || _grouping != defaults.Grouping
                || _sort != defaults.Sort || _descending != defaults.Descending || _hiddenHarnesses.Count > 0;
        }
    }

    /// True when a filter changes which sessions are listed, rather than how.
    public bool HasActiveFilters => IsScopeFiltered || HasHidingFilters;

    void RaiseFilters() {
        this.RaisePropertyChanged(nameof(FiltersDiffer));
        this.RaisePropertyChanged(nameof(CanResetFilters));
        this.RaisePropertyChanged(nameof(HasActiveFilters));
        this.RaisePropertyChanged(nameof(HasHidingFilters));
    }

    /// True when a filter can hide sessions the list holds by default. Team scope only adds some.
    public bool HasHidingFilters => _state != RailState.All || IsHarnessNarrowed || IsScopeFiltered && IsMine;

    /// What an empty rail says: whether there is nothing, or the filters hide it.
    public string EmptyText => HasHidingFilters ? "No sessions match the filters"
        : _shownProject is { Joined: false } project ? $"Nothing in {project.Name} is visible to you. You can ask to join it on the web."
        : "No sessions";

    /// The empty list of a project the viewer could still join links to where they can ask.
    public bool OffersProjectOnWeb => !HasHidingFilters && OpenProjectOnWebCommand is not null && _shownProject is { Joined: false, Slug.Length: > 0 };
    public ReactiveCommand<Unit, Unit>? OpenProjectOnWebCommand { get; }

    void RaiseEmpty() {
        this.RaisePropertyChanged(nameof(EmptyText));
        this.RaisePropertyChanged(nameof(OffersProjectOnWeb));
    }

    public ReactiveCommand<RailScope, Unit> SetScopeCommand { get; }
    public ReactiveCommand<RailState, Unit> SetStateCommand { get; }
    public ReactiveCommand<RailGrouping, Unit> SetGroupingCommand { get; }
    public ReactiveCommand<RailSort, Unit> SetSortCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleDirectionCommand { get; }
    public ReactiveCommand<Unit, Unit> CreateWorkItemCommand { get; }
    public ReactiveCommand<RailProject?, Unit> SetProjectCommand { get; }
    public ReactiveCommand<Unit, Unit> RestoreRemovedCommand { get; }
    /// Folds every group while any is open, else opens them all.
    public ReactiveCommand<Unit, Unit> ToggleAllExpandedCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleAllWorkItemsExpandedCommand { get; }

    public bool HasRemoved => _removed.Count > 0;
    public string RestoreRemovedText {
        get {
            var workItems = _removed.Count(IsWorkItemKey);
            var sessions = _removed.Count - workItems;
            return "Show " + string.Join(" and ", new[] { Counted(sessions, "removed session"), Counted(workItems, "removed work item") }.OfType<string>());

            static string? Counted(int count, string noun) => count == 0 ? null : $"{count} {noun}{(count == 1 ? "" : "s")}";
        }
    }
    public ReactiveCommand<Unit, Unit> ToggleAllHarnessesCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowAllHarnessesCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearScopeFilterCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearStateFilterCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearHidingFiltersCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetFiltersCommand { get; }

    public RailPreferences Preferences =>
        new(_scope, State, Grouping, Sort, Descending, [.. _collapsed.Order(StringComparer.Ordinal)], Project,
            [.. _removed.Order(StringComparer.Ordinal)], [.. _created], _unjoinedScope,
            _hiddenHarnesses.Count == 0 ? null
                : [.. Harnesses.Where(h => !IsShown(h)).SelectMany(h => h.Vendors).Order(StringComparer.Ordinal)]);

    readonly ObservableAsPropertyHelper<bool> _isEmpty;
    public bool IsEmpty => _isEmpty.Value;
    readonly ObservableAsPropertyHelper<bool> _anyExpanded;
    public bool AnyExpanded => _anyExpanded.Value;
    readonly ObservableAsPropertyHelper<bool> _canFoldSessions;
    /// False for an empty list and for the one headerless group No grouping leaves.
    public bool CanFoldSessions => _canFoldSessions.Value;
    readonly ObservableAsPropertyHelper<bool> _anyWorkItemExpanded;
    public bool AnyWorkItemExpanded => _anyWorkItemExpanded.Value;
    readonly ObservableAsPropertyHelper<bool> _canFoldWorkItems;
    /// False when no listed work item currently has sessions to fold or unfold.
    public bool CanFoldWorkItems => _canFoldWorkItems.Value;

    readonly ObservableAsPropertyHelper<string?> _liveNotShownText;
    public string? LiveNotShownText => _liveNotShownText.Value;
    public ReactiveCommand<Unit, Unit> OpenPreviousSessionCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenNextSessionCommand { get; }

    readonly ObservableCollectionExtended<RailGroupViewModel> _workItemGroupsSource = new();
    /// The picked project's open work items holding the viewer's sessions, or created by the viewer, the latest worked on first,
    /// at most <see cref="WorkItemsShown"/>; a teammate's session in one does not count.
    public ReadOnlyObservableCollection<RailGroupViewModel> WorkItemGroups { get; }
    readonly ObservableCollectionExtended<RailGroupViewModel> _sessionGroupsSource = new();
    /// The sessions outside those work items, grouped, sorted and filtered the user's way.
    public ReadOnlyObservableCollection<RailGroupViewModel> SessionGroups { get; }
    /// Both sections in the order the rail draws them.
    public IReadOnlyList<RailGroupViewModel> Groups => [.. _workItemGroupsSource, .. _sessionGroupsSource];

    /// The picked project's open work items, read again on every change to them; the Work items page shows the same read.
    /// Null for a read that failed, only when the project has had no read yet.
    public IObservable<(RailProject? Project, RailWorkItems? Read)> ProjectWorkItems { get; }

    readonly ObservableAsPropertyHelper<(int Count, int Failed)> _attention;
    /// Independent of display filters: a hidden row can still need the user.
    public (int Count, int Failed) Attention => _attention.Value;

    public SessionRailViewModel(
            IAgentDirectory directory,
            Action<string> openLocalSession, Action<string> openRemoteSession, TimeProvider time,
            IObservable<IReadOnlySet<string>>? agentsWithPending = null,
            IObservable<IReadOnlySet<string>>? agentsAwaitingAnswer = null,
            IObservable<IReadOnlyDictionary<string, RunningWork>>? agentsRunningWork = null,
            IObservable<IReadOnlyDictionary<string, RailPullRequestSummary>>? pullRequests = null,
            Action<string, AgentOrigin, PullRequestSubjectDto?>? openPullRequest = null,
            Action<string>? openServerSession = null,
            IServerSessionsService? sessions = null,
            RailPreferences? preferences = null,
            Action<RailPreferences>? persistPreferences = null,
            bool scopeLocked = false,
            IObserver<Func<AgentRow, bool>>? shownRows = null,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null,
            Func<string, Task<RailPreferences>>? bindUserPreferences = null,
            IObservable<IReadOnlyList<RailProject>?>? projects = null,
            Func<string, CancellationToken, Task<RailWorkItems?>>? readWorkItems = null,
            IObservable<Unit>? workItemsChanged = null,
            IObservable<IReadOnlySet<string>>? suggestedSessions = null,
            Action<AgentRow>? stopSession = null, Action? closeWorkspace = null,
            Action<Action>? afterPaint = null,
            Func<string, string, Task<bool>>? fileSession = null, Func<string, string, Task<bool>>? unfileSession = null,
            IAppNotifier? notifier = null,
            Func<AgentRow, string, CancellationToken, Task<SessionRenameResult>>? renameSession = null,
            Func<AgentRow, bool>? canRenameSession = null,
            Func<string, string, Task<bool>>? renameWorkItem = null,
            Func<string, string, Task<string?>>? createWorkItem = null,
            Action<string>? openWorkItem = null,
            Action<string>? openProjectOnWeb = null,
            Func<string, string, string?, Task<string?>>? createProjectWorkItem = null,
            IObservable<SessionModelCatalog>? models = null,
            IRailSessionActions? sessionActions = null) {
        _directory = directory;
        _createWorkItem = createWorkItem;
        _createProjectWorkItem = createProjectWorkItem;
        if (openProjectOnWeb is not null)
            OpenProjectOnWebCommand = ReactiveCommand.Create(() => {
                if (_shownProject?.Slug is { Length: > 0 } slug) openProjectOnWeb(slug);
            }).DisposeWith(_disposables);
        _renameSession = renameSession;
        _renameWorkItem = renameWorkItem;
        _openWorkItem = openWorkItem;
        _fileSession = fileSession;
        _unfileSession = unfileSession;
        _notifier = notifier;
        _closeWorkspace = closeWorkspace;
        _afterPaint = afterPaint ?? PostAfterPaint;
        openLocalSession = SelectingFirst("local:", openLocalSession);
        openRemoteSession = SelectingFirst("remote:", openRemoteSession);
        if (openServerSession is not null) openServerSession = SelectingFirst("server:", openServerSession);
        _actions = [
            new(LucideIconKind.Pencil, _ => "Rename",
                row => renameSession is not null && canRenameSession is not null && row.SessionId is { Length: > 0 } && canRenameSession(row),
                rows => BeginRename(rows[0]), SingleRow: true),
            new(LucideIconKind.FolderPlus, _ => "Convert to work item",
                row => createWorkItem is not null && OffersWorkItem && row.Title is { Length: > 0 } && row.SessionId is { Length: > 0 } id && !IsFiled(id),
                rows => _ = ConvertToWorkItemAsync(rows[0]), SingleRow: true),
            new(LucideIconKind.CircleStop, rows => rows[0].IsAttached ? AttachedAgentCopy.DisconnectSteering : "Stop",
                row => stopSession is not null && RailSessionViewModel.Stoppable(row), rows => stopSession!(rows[0]), SingleRow: true),
            new(LucideIconKind.Lock, _ => "Make private",
                row => sessionActions is not null && RailSessionActions.OwnsSession(row),
                rows => _ = sessionActions!.MakePrivateAsync(rows[0], MenuLabel(rows[0])), SingleRow: true),
            new(LucideIconKind.Trash, _ => "Delete from kcap…",
                row => sessionActions is not null && RailSessionActions.CanDelete(row),
                rows => _ = sessionActions!.DeleteAsync(rows[0], MenuLabel(rows[0])), SingleRow: true),
            new(LucideIconKind.EyeOff, rows => rows.Count == 1 ? "Remove from sidebar" : $"Remove {rows.Count} from sidebar",
                row => SessionIds.Canonical(row.SessionId) is not null, Remove),
        ];
        _disposables.Add(_marked);
        _disposables.Add(_showListFallback);
        _sessions = sessions;
        _persist = persistPreferences;
        _time = time;
        var initial = preferences ?? RailPreferences.Default;
        IsScopeLocked = scopeLocked;
        _scope = initial.Scope;
        _unjoinedScope = initial.UnjoinedScope;
        _state = initial.State;
        _grouping = Readable(initial.Grouping);
        _sort = initial.Sort;
        _descending = initial.Descending;
        _project = initial.Project;
        _shownProject = _project;
        _shownScope = Scope;
        // Assumed until a read says otherwise, so a project opens in its work items rather than flickering through repositories.
        _workItemsOffered = readWorkItems is not null;
        _collapsed = new HashSet<string>(initial.Collapsed, StringComparer.Ordinal);
        _removed = new HashSet<string>(initial.Removed ?? [], StringComparer.Ordinal);
        _created = [.. initial.Created ?? []];
        Harnesses = [.. HarnessRegistry.Entries.Select(e => new RailHarnessOption(
            [.. e.Members.Select(id => id.VendorId)], e.Label, SetHarnessShown, ShowOnlyHarness))];
        foreach (var option in Harnesses) option.DisposeWith(_disposables);
        _hiddenHarnesses = KnownHarnesses(initial.HiddenHarnesses);
        foreach (var option in Harnesses) option.Sync(IsShown(option));
        _today = LocalDay(_time.GetUtcNow());
        sessions?.List(_project?.Id, Scope);
        SetScopeCommand = ReactiveCommand.Create<RailScope>(scope => Scope = scope).DisposeWith(_disposables);
        SetStateCommand = ReactiveCommand.Create<RailState>(state => State = state).DisposeWith(_disposables);
        SetGroupingCommand = ReactiveCommand.Create<RailGrouping>(grouping => Grouping = grouping).DisposeWith(_disposables);
        SetSortCommand = ReactiveCommand.Create<RailSort>(sort => Sort = sort).DisposeWith(_disposables);
        ToggleDirectionCommand = ReactiveCommand.Create(() => { Descending = !Descending; }).DisposeWith(_disposables);
        SetProjectCommand = ReactiveCommand.Create<RailProject?>(project => Project = project).DisposeWith(_disposables);
        RestoreRemovedCommand = ReactiveCommand.Create(() => SetRemoved([], persist: true)).DisposeWith(_disposables);
        ToggleAllExpandedCommand = ReactiveCommand.Create(ToggleAllExpanded).DisposeWith(_disposables);
        ToggleAllWorkItemsExpandedCommand = ReactiveCommand.Create(ToggleAllWorkItemsExpanded).DisposeWith(_disposables);
        CreateWorkItemCommand = ReactiveCommand.Create(() => { _ = CreateWorkItemAsync(); },
            this.WhenAnyValue(x => x.NewWorkItemTitle, title => !string.IsNullOrWhiteSpace(title))).DisposeWith(_disposables);
        ToggleAllHarnessesCommand = ReactiveCommand.Create(ToggleAllHarnesses).DisposeWith(_disposables);
        ShowAllHarnessesCommand = ReactiveCommand.Create(() => SetAllHarnessesShown(true)).DisposeWith(_disposables);
        ClearScopeFilterCommand = ReactiveCommand.Create(() => { Scope = DefaultScope; }).DisposeWith(_disposables);
        ClearStateFilterCommand = ReactiveCommand.Create(() => { State = RailState.All; }).DisposeWith(_disposables);
        ClearHidingFiltersCommand = ReactiveCommand.Create(ClearHidingFilters).DisposeWith(_disposables);
        ResetFiltersCommand = ReactiveCommand.Create(ResetFilters).DisposeWith(_disposables);
        OpenPreviousSessionCommand = ReactiveCommand.Create(() => { OpenAdjacent(-1); }).DisposeWith(_disposables);
        OpenNextSessionCommand = ReactiveCommand.Create(() => { OpenAdjacent(1); }).DisposeWith(_disposables);
        _workItemRowFilter = new BehaviorSubject<Func<AgentRow, bool>>(RowFilter(project: null)).DisposeWith(_disposables);
        _stateFilter = new BehaviorSubject<Func<AgentRow, bool>>(StateFilter()).DisposeWith(_disposables);
        _stateChanges = new BehaviorSubject<RailState>(_state).DisposeWith(_disposables);
        _rowComparer = new BehaviorSubject<IComparer<RailSessionViewModel>>(RowComparer(_sort, _descending)).DisposeWith(_disposables);
        _groupComparer = new BehaviorSubject<IComparer<RailGroupViewModel>>(GroupComparer(_grouping, _sort, _descending)).DisposeWith(_disposables);
        _workItemComparer = new BehaviorSubject<IComparer<RailGroupViewModel>>(WorkItemComparer([])).DisposeWith(_disposables);
        _groupingChanges = new BehaviorSubject<RailGrouping>(_grouping).DisposeWith(_disposables);
        _sortChanges = new BehaviorSubject<RailSort>(_sort).DisposeWith(_disposables);
        _projectChanges = new BehaviorSubject<RailProject?>(_project).DisposeWith(_disposables);
        _disposables.Add(_regroup);
        _disposables.Add(_workItems);
        _disposables.Add(_workItemOf);
        if (shownRows is not null)
            _stateFilter.CombineLatest(_workItemRowFilter, _workItemOf, (state, all, workItemOf) => (Func<AgentRow, bool>)(row =>
                    state(row) || all(row) && row.SessionId is { } id && workItemOf.ContainsKey(id)))
                .Subscribe(shownRows.OnNext).DisposeWith(_disposables);
        directory.Rows.Connect().Subscribe(NoteArrivals).DisposeWith(_disposables);

        var ageTicks = new Subject<Unit>().DisposeWith(_disposables);
        time.CreateTimer(_ => RxSchedulers.MainThreadScheduler.Schedule(() => { if (!ageTicks.IsDisposed) ageTicks.OnNext(Unit.Default); }),
            null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)).DisposeWith(_disposables);
        // The day groups are named against today; at midnight the names move, the keys do not.
        ageTicks.Subscribe(_ => {
            var today = LocalDay(_time.GetUtcNow());
            if (today == _today) return;
            _today = today;
            foreach (var group in _sessionGroupsSource.Where(g => g.Kind == RailGrouping.Date)) group.Relabel(LabelFor(group.Key, RailGrouping.Date));
        }).DisposeWith(_disposables);
        IObservable<string?> selected = _selectedSessionKeyChanges;
        // PermissionService.AgentsWithPending emits from background continuations; marshal once
        // here so every nested OAPH downstream sees
        // it on the UI thread without adding its own ObserveOn.
        var pending = (agentsWithPending ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty))
            .ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var answering = (agentsAwaitingAnswer ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty))
            .ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var suggested = suggestedSessions?.ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var attentionFilter = pending.CombineLatest(answering, (permissions, answers) =>
            (Func<AgentRow, bool>)(row => AgentAttention.NeedsAttention(row) || permissions.Contains(row.Id) || answers.Contains(row.Id)));
        _attention = directory.Rows.Connect()
            .Filter(attentionFilter)
            .QueryWhenChanged(rows => (rows.Count, Failed: rows.Items.Count(row => row.Status == "Failed")))
            .DistinctUntilChanged()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, x => x.Attention, initialValue: (0, 0))
            .DisposeWith(_disposables);
        // Marshaled once here, like `pending` above, so every nested OAPH downstream sees it on
        // the UI thread without its own ObserveOn.
        var stale = directory.RemoteStale.ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var prs = (pullRequests ?? Observable.Return<IReadOnlyDictionary<string, RailPullRequestSummary>>(
                FrozenDictionary<string, RailPullRequestSummary>.Empty)).ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var localOnAppServer = directory.LocalDaemonOnAppServer.ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var work = (agentsRunningWork ?? Observable.Return<IReadOnlyDictionary<string, RunningWork>>(
                FrozenDictionary<string, RunningWork>.Empty)).ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();
        var wakeUpMap = (wakeUps ?? Observable.Return<IReadOnlyDictionary<string, SessionWakeUps>>(
                FrozenDictionary<string, SessionWakeUps>.Empty)).ObserveOn(RxSchedulers.MainThreadScheduler).Replay(1).RefCount();

        _liveNotShownText = (sessions?.LiveNotShown ?? Observable.Return(0))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Select(n => n > 0 ? $"{n} more live session{(n == 1 ? "" : "s")} · narrow the scope" : null)
            .ToProperty(this, x => x.LiveNotShownText, initialValue: null).DisposeWith(_disposables);

        // The lane names the viewer after the rail has opened in the last user's shape; a read that
        // fails keeps the shape already showing.
        if (sessions is not null && bindUserPreferences is not null)
            Observable.Switch(sessions.ViewerUserId
                    .Where(id => id is { Length: > 0 })
                    .DistinctUntilChanged()
                    .Select(id => Observable.FromAsync(() => bindUserPreferences(id!)).Catch(Observable.Empty<RailPreferences>())))
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(ApplyPreferences)
                .DisposeWith(_disposables);

        // Working implies status Running, so the cheap filter runs before the hop to the UI thread.
        directory.Rows.Connect()
            .Filter(row => row.Status == "Running")
            .ToCollection()
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .CombineLatest(work, (rows, running) => (IReadOnlyList<AgentRow>)[.. rows.Where(row =>
                SessionStatusDots.ForRow(row, pending: false, work: running.GetValueOrDefault(row.Key)).Kind == AgentStatusKind.Working)])
            .Subscribe(rows => {
                if (_disposables.IsDisposed) return;
                _working = rows;
                var options = Options(_projects, _project, rows);
                if (!options.SequenceEqual(_projectOptions)) ProjectOptions = options;
            }).DisposeWith(_disposables);

        projects?.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(list => {
            if (_disposables.IsDisposed) return;
            _projects = list;
            ProjectOptions = Options(list, _project, _working);
            Project = Current(_project);
        }).DisposeWith(_disposables);

        ProjectWorkItems = readWorkItems is null ? Observable.Never<(RailProject?, RailWorkItems?)>()
            : Observable.Switch(_projectChanges.DistinctUntilChanged(project => project?.Id)
                    .Select(project => project is null ? Observable.Return<(RailProject?, RailWorkItems?)>((null, null))
                        : Observable.Switch((workItemsChanged ?? Observable.Never<Unit>()).StartWith(Unit.Default)
                                .Select(_ => Observable.FromAsync(ct => readWorkItems(project.Id, ct)).Catch(Observable.Return<RailWorkItems?>(null))))
                            // A failed re-read keeps the last one showing.
                            .Where((read, at) => at == 0 || read is not null)
                            .Select(read => ((RailProject?)project, read))))
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Replay(1).RefCount();
        ProjectWorkItems.Subscribe(next => {
            if (_disposables.IsDisposed || next.Project is not { } project || project.Id != _project?.Id || next.Read is not { } read) return;
            if (project.Id != _shownProject?.Id) {
                _nextRead = (project.Id, read);
                return;
            }
            AdoptRead(project.Id, read);
        }).DisposeWith(_disposables);

        sessions?.Settled.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(listing => {
            if (!_disposables.IsDisposed && IsSwitching && listing == new SessionListing(_project?.Id, Scope)) ShowList();
        }).DisposeWith(_disposables);

        WorkItemGroups = new ReadOnlyObservableCollection<RailGroupViewModel>(_workItemGroupsSource);
        SessionGroups = new ReadOnlyObservableCollection<RailGroupViewModel>(_sessionGroupsSource);
        var outsideWorkItems = _stateFilter.CombineLatest(_workItemOf, (state, workItemOf) =>
            (Func<AgentRow, bool>)(row => state(row) && !(row.SessionId is { } id && workItemOf.ContainsKey(id))));
        Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                handler => _sessionGroupsSource.CollectionChanged += handler, handler => _sessionGroupsSource.CollectionChanged -= handler)
            .Subscribe(_ => {
                QualifyRepositoryLabels();
                UpdateGroupSectionStarts();
            })
            .DisposeWith(_disposables);
        directory.Rows.Connect()
            .Filter(outsideWorkItems)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Group(GroupKeyOf, _regroup)
            .Transform(g => new RailGroupViewModel(
                g.Key, g.Cache.Connect(), _grouping, LabelFor(g.Key, _grouping, g), selected, pending, stale, openLocalSession, openRemoteSession, time,
                answering, work, prs, localOnAppServer, openPullRequest, _grouping == RailGrouping.None || !_collapsed.Contains(g.Key), expanded => {
                    if (expanded) _collapsed.Remove(g.Key);
                    else _collapsed.Add(g.Key);
                    Persist();
                }, ageTicks, openServerSession, _groupingChanges, _rowComparer, _sortChanges, models: models, suggested: suggested, marked: _marked, wakeUps: wakeUpMap, unreadKeys: _unreadKeys, frontSessionKey: _frontSessionKeyChanges))
            .DisposeMany()
            .SortAndBind(_sessionGroupsSource, _groupComparer)
            .Subscribe()
            .DisposeWith(_disposables);
        _workItems.Connect()
            .TransformWithInlineUpdate(item => {
                var key = WorkItemKey(item.Id);
                var rows = directory.Rows.Connect()
                    .Filter(_workItemRowFilter.CombineLatest(_workItemOf, (all, workItemOf) => (Func<AgentRow, bool>)(row =>
                        all(row) && row.SessionId is { } id && workItemOf.GetValueOrDefault(id) == item.Id)))
                    .ObserveOn(RxSchedulers.MainThreadScheduler);
                return new RailGroupViewModel(
                    key, rows, RailGrouping.None, item.Title, selected, pending, stale, openLocalSession, openRemoteSession, time, answering, work,
                    prs, localOnAppServer, openPullRequest, _openWorkItems.Contains(key), expanded => {
                        if (expanded) _openWorkItems.Add(key);
                        else _openWorkItems.Remove(key);
                    }, ageTicks, openServerSession, Observable.Return(RailGrouping.None), _rowComparer, _sortChanges, item,
                    models: models, marked: _marked, wakeUps: wakeUpMap, selectedWorkItem: _selectedWorkItemChanges, openSessionKey: _openSessionKeyChanges, unreadKeys: _unreadKeys, frontSessionKey: _frontSessionKeyChanges);
            }, (group, item) => group.UpdateWorkItem(item))
            .DisposeMany()
            .FilterOnObservable(group => group.IsListed)
            .SortAndBind(_workItemGroupsSource, _workItemComparer)
            .Subscribe()
            .DisposeWith(_disposables);
        Changed(_workItemGroupsSource).Subscribe(_ => {
            this.RaisePropertyChanged(nameof(ShowsWorkItems));
            this.RaisePropertyChanged(nameof(ShowsViewAllWorkItems));
        }).DisposeWith(_disposables);
        sessions?.ViewerIds.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(ids => {
            if (_disposables.IsDisposed) return;
            _viewerIds = ids;
            ApplyWorkItems();
        }).DisposeWith(_disposables);
        // What each harness would show here, hidden or not.
        directory.Rows.Connect()
            .Filter(_stateFilter.Select(_ => {
                var (state, listed) = (_state, RowFilter(_shownProject));
                return (Func<AgentRow, bool>)(row => StateMatches(state, row) && listed(row));
            }))
            .QueryWhenChanged(rows => rows.Items.CountBy(row => row.Vendor, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(StringComparer.OrdinalIgnoreCase))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(counts => {
                foreach (var option in Harnesses) option.Count = option.Vendors.Sum(v => counts.GetValueOrDefault(v));
            })
            .DisposeWith(_disposables);
        // The groups, not the directory: a state filter that leaves nothing is an empty rail too.
        _isEmpty = Observable.Merge(Changed(_workItemGroupsSource), Changed(_sessionGroupsSource))
            .Select(_ => Groups.Count == 0)
            .DistinctUntilChanged()
            .ToProperty(this, x => x.IsEmpty, initialValue: Groups.Count == 0)
            .DisposeWith(_disposables);
        _anyExpanded = AnyExpandedIn(_sessionGroupsSource)
            .ToProperty(this, x => x.AnyExpanded, initialValue: _sessionGroupsSource.Any(group => group.IsExpanded))
            .DisposeWith(_disposables);
        _canFoldSessions = Changed(_sessionGroupsSource)
            .Select(_ => _sessionGroupsSource.Any(group => group.ShowsHeader))
            .DistinctUntilChanged()
            .ToProperty(this, x => x.CanFoldSessions, initialValue: _sessionGroupsSource.Any(group => group.ShowsHeader))
            .DisposeWith(_disposables);
        _anyWorkItemExpanded = _workItemGroupsSource.ToObservableChangeSet()
            .AutoRefresh(group => group.IsExpanded)
            .AutoRefresh(group => group.HasSessions)
            .ToCollection()
            .Select(all => all.Any(group => group is { HasSessions: true, IsExpanded: true }))
            .DistinctUntilChanged()
            .ToProperty(this, x => x.AnyWorkItemExpanded, initialValue: _workItemGroupsSource.Any(group => group is { HasSessions: true, IsExpanded: true }))
            .DisposeWith(_disposables);
        _canFoldWorkItems = _workItemGroupsSource.ToObservableChangeSet()
            .AutoRefresh(group => group.HasSessions)
            .ToCollection()
            .Select(all => all.Any(group => group.HasSessions))
            .DistinctUntilChanged()
            .ToProperty(this, x => x.CanFoldWorkItems, initialValue: _workItemGroupsSource.Any(group => group.HasSessions))
            .DisposeWith(_disposables);

        static IObservable<bool> AnyExpandedIn(ObservableCollectionExtended<RailGroupViewModel> groups) =>
            groups.ToObservableChangeSet()
                .AutoRefresh(group => group.IsExpanded)
                .ToCollection()
                .Select(all => all.Any(group => group.IsExpanded))
                .DistinctUntilChanged();

        static IObservable<Unit> Changed(INotifyCollectionChanged groups) =>
            Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                handler => groups.CollectionChanged += handler, handler => groups.CollectionChanged -= handler).Select(_ => Unit.Default);
    }

    void ToggleAllExpanded() {
        var expand = !AnyExpanded;
        _applying = true;
        try {
            foreach (var group in SessionGroups.Where(group => group.ShowsHeader).ToList()) group.SetExpanded(expand);
        } finally {
            _applying = false;
        }
        Persist();
    }

    void ToggleAllWorkItemsExpanded() {
        var expand = !AnyWorkItemExpanded;
        foreach (var group in WorkItemGroups.Where(group => group.HasSessions).ToList()) group.SetExpanded(expand);
    }

    void ClearHidingFilters() {
        if (_disposables.IsDisposed) return;
        _applying = true;
        try {
            if (IsMine) Scope = DefaultScope;
            State = RailState.All;
            SetHiddenHarnesses([]);
        } finally {
            _applying = false;
        }
        Persist();
    }

    void ResetFilters() {
        if (_disposables.IsDisposed) return;
        var defaults = RailPreferences.Default;
        _applying = true;
        try {
            Scope = DefaultScope;
            State = defaults.State;
            Grouping = defaults.Grouping;
            Sort = defaults.Sort;
            Descending = defaults.Descending;
            SetHiddenHarnesses([]);
        } finally {
            _applying = false;
        }
        Persist();
    }

    /// Another user's remembered shape, or this user's set now that the lane has named them: applied
    /// without writing it back.
    public void ApplyPreferences(RailPreferences preferences) {
        if (_disposables.IsDisposed) return;
        _applying = true;
        try {
            ApplyScopes(preferences);
            State = preferences.State;
            Grouping = preferences.Grouping;
            Sort = preferences.Sort;
            Descending = preferences.Descending;
            Project = Current(preferences.Project);
            SetHiddenHarnesses(preferences.HiddenHarnesses ?? []);
            _collapsed = new HashSet<string>(preferences.Collapsed, StringComparer.Ordinal);
            _created = [.. preferences.Created ?? []];
            SetRemoved(preferences.Removed ?? [], persist: false);
            foreach (var group in SessionGroups) group.ApplyExpanded(!group.ShowsHeader || !_collapsed.Contains(group.Key));
        } finally {
            _applying = false;
        }
    }

    void ApplyScopes(RailPreferences preferences) {
        var was = Scope;
        (_scope, _unjoinedScope) = (preferences.Scope, preferences.UnjoinedScope);
        if (Scope == was) return;
        RaiseScope();
        SwitchList();
    }

    public void NotifySessionOpened(string agentId, AgentOrigin origin) {
        var key = origin switch {
            AgentOrigin.Remote => $"remote:{agentId}",
            AgentOrigin.Server => $"server:{agentId}",
            _ => $"local:{agentId}",
        };
        var row = _directory.Rows.Lookup(key);
        if (!row.HasValue && origin == AgentOrigin.Local)
            row = _directory.Rows.Lookup($"pending:{agentId}");
        if (!row.HasValue) return;
        var groupKey = row.Value.SessionId is { } id && WorkItemOf.GetValueOrDefault(id) is { } workItem
            ? WorkItemKey(workItem) : GroupKeyOf(row.Value);
        _collapsed.Remove(groupKey);
        Groups.FirstOrDefault(group => group.Key == groupKey)?.Expand();
    }

    /// Opens the row `step` places from the selected one in the order the rail draws, skipping rows
    /// in folded groups and stopping at either end. With nothing selected it starts from the end it
    /// moves away from.
    internal bool OpenAdjacent(int step) {
        if (_disposables.IsDisposed) return false;
        var rows = Groups.SelectMany(group => group.Sessions.Select(row => (Row: row, Shown: group.IsExpanded))).ToList();
        var at = rows.FindIndex(r => r.Row.IsSelected);
        if (at < 0) at = step > 0 ? -1 : rows.Count;
        for (var i = at + step; i >= 0 && i < rows.Count; i += step) {
            if (!rows[i].Shown) continue;
            rows[i].Row.OpenCommand.Execute().Subscribe();
            return true;
        }
        return false;
    }

    /// Hides the session for this user, by its id, so it stays gone when its daemon row hands over to the server's.
    void Remove(IReadOnlyList<AgentRow> rows) {
        if (_disposables.IsDisposed) return;
        if (rows.Any(row => row.Key == _openSessionKey)) _closeWorkspace?.Invoke();
        SetRemoved(_removed.Concat(rows.Select(row => SessionIds.Canonical(row.SessionId)).OfType<string>()), persist: true);
    }

    void RemoveWorkItem(string id) {
        if (_disposables.IsDisposed) return;
        if (_openSessionKey is { } open && _directory.Rows.Lookup(open) is { HasValue: true } row
            && row.Value.SessionId is { } session && WorkItemOf.GetValueOrDefault(session) == id)
            _closeWorkspace?.Invoke();
        SetRemoved(_removed.Append(WorkItemKey(id)), persist: true);
    }

    // Disposing the subjects makes their Value throw, and a quit keeps calling in after Dispose.
    IReadOnlySet<string> Marked => _disposables.IsDisposed ? FrozenSet<string>.Empty : _marked.Value;
    IReadOnlyDictionary<string, string> WorkItemOf => _disposables.IsDisposed ? FrozenDictionary<string, string>.Empty : _workItemOf.Value;

    public bool HasMarks => Marked.Count > 0;

    /// Adds the row to the marked rows, or takes it out.
    public void ToggleMark(RailSessionViewModel row) {
        var marked = new HashSet<string>(Marked, StringComparer.Ordinal);
        if (!marked.Remove(row.Key)) marked.Add(row.Key);
        _markAnchor = row.Key;
        SetMarks(marked);
    }

    /// Marks every shown row from the last one toggled, or the open one, through this one.
    public void ExtendMarks(RailSessionViewModel row) {
        var shown = ShownRows();
        var to = shown.IndexOf(row);
        var from = shown.FindIndex(r => r.Key == (_markAnchor ?? _openSessionKey));
        if (to < 0) return;
        if (from < 0) from = to;
        var marked = new HashSet<string>(Marked, StringComparer.Ordinal);
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++) marked.Add(shown[i].Key);
        _markAnchor ??= row.Key;
        SetMarks(marked);
    }

    public void ClearMarks() {
        _markAnchor = null;
        if (HasMarks) SetMarks([]);
    }

    void SetMarks(IEnumerable<string> keys) {
        if (_disposables.IsDisposed) return;
        _marked.OnNext(keys.ToFrozenSet(StringComparer.Ordinal));
        this.RaisePropertyChanged(nameof(HasMarks));
    }

    /// The menu for a row: over the marked rows when it is one of them, else over it alone.
    public IReadOnlyList<RowMenuItem> MenuFor(RailSessionViewModel row) {
        if (!Marked.Contains(row.Key)) ClearMarks();
        IReadOnlyList<AgentRow> targets = HasMarks
            ? [.. ShownRows().Where(r => Marked.Contains(r.Key)).Select(r => r.Row)]
            : [row.Row];
        var items = new List<RowMenuItem>();
        foreach (var action in _actions) {
            if (action.SingleRow && targets.Count > 1) continue;
            IReadOnlyList<AgentRow> rows = [.. targets.Where(action.AppliesTo)];
            if (rows.Count == 0) continue;
            items.Add(new(action.Icon, action.Label(rows), () => {
                action.Run(rows);
                ClearMarks();
            }));
        }
        return items;
    }

    static string MenuLabel(AgentRow row) =>
        !string.IsNullOrWhiteSpace(row.Title) ? row.Title : string.IsNullOrEmpty(row.Vendor) ? "Session" : row.Vendor;

    /// The menu for a work item's header.
    public IReadOnlyList<RowMenuItem> MenuFor(RailGroupViewModel group) {
        ClearMarks();
        if (group.WorkItemId is not { } id) return [];
        var items = new List<RowMenuItem>();
        if (_openWorkItem is { } open) items.Add(new(LucideIconKind.FolderOpen, "Open", () => open(id)));
        if (_renameWorkItem is { } rename) {
            var original = group.Label;
            string? mine = null;
            // Relabels the header alone: regrouping the whole rail holds the frame that closes the field.
            items.Add(new(LucideIconKind.Pencil, "Rename", () => BeginRename(original, "work item", shown => {
                if (shown is not null) {
                    _retitled[id] = mine = shown;
                    group.Relabel(shown);
                    return;
                }
                // A later rename's title stays; otherwise the latest read's, which may be newer than the menu's.
                if (_retitled.TryGetValue(id, out var current) && current != mine) return;
                _retitled.Remove(id);
                group.Relabel(_read.FirstOrDefault(item => item.Id == id)?.Title ?? original);
            }, async title => new SessionRenameResult(await rename(id, title), null, null), editor => group.TitleEditor = editor)));
        }
        items.Add(new(LucideIconKind.EyeOff, "Remove from sidebar", () => RemoveWorkItem(id)));
        return items;
    }

    void BeginRename(AgentRow row) {
        if (_renameSession is not { } rename || Groups.SelectMany(g => g.Sessions).FirstOrDefault(r => r.Key == row.Key) is not { } shown) return;
        string? mine = null;
        BeginRename(row.Title ?? "", "session", title => {
            if (title is null) shown.ForgetRenamed(mine);
            else shown.ShowRenamed(mine = title);
        }, title => rename(row, title, CancellationToken.None),
            editor => shown.TitleEditor = editor);
    }

    /// One rename at a time: starting another ends the one open. Saving shows the new title at once and puts the old one
    /// back only when the server refuses it.
    void BeginRename(string title, string subject, Action<string?> showTitle, Func<string, Task<SessionRenameResult>> send,
            Action<SessionTitleEditorViewModel?> show) {
        if (_disposables.IsDisposed) return;
        EndRename();
        _renaming?.Dispose();
        var editor = new SessionTitleEditorViewModel(Observable.Return(title), Observable.Return(true), (next, ct) => {
            showTitle(next);
            // Off the UI thread: the client's setup runs before its first await and would hold the frame that closes the field.
            _ = SettleRenameAsync(Task.Run(() => send(next)), subject, () => showTitle(null));
            return Task.FromResult(new SessionRenameResult(true, next, null));
        }, _notifier ?? new AppNotifier(), subject);
        _renaming = editor;
        _endRename = () => show(null);
        editor.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(SessionTitleEditorViewModel.IsEditing) && !editor.IsEditing && ReferenceEquals(editor, _renaming)) EndRename();
        };
        show(editor);
        editor.BeginEditCommand.Execute().Subscribe();
    }

    async Task SettleRenameAsync(Task<SessionRenameResult> sent, string subject, Action revert) {
        SessionRenameResult result;
        try {
            result = await sent;
        } catch (Exception) {
            result = new SessionRenameResult(false, null, null);
        }
        if (result.Applied || _disposables.IsDisposed) return;
        revert();
        _notifier?.Notify(SessionTitleEditorViewModel.FailureCopy(result.Reason, subject));
    }

    void EndRename() {
        var end = _endRename;
        _endRename = null;
        end?.Invoke();
    }

    /// The rows a drag starting on this one carries: the marked rows when it is one of them, else it alone.
    public IReadOnlyList<RailSessionViewModel> Picked(RailSessionViewModel row) =>
        Marked.Contains(row.Key) ? [.. ShownRows().Where(r => Marked.Contains(r.Key))] : [row];

    /// Dropping the sessions under a work item files them there; a null work item takes them out of theirs.
    /// Null when the drop would change nothing.
    public Action? DropOn(IEnumerable<string> sessions, string? workItemId) {
        var workItemOf = WorkItemOf;
        if (workItemId is { } target) {
            List<string> moving = [.. sessions.Where(id => workItemOf.GetValueOrDefault(id) != target)];
            return _fileSession is not { } file || moving.Count == 0 ? null : () => {
                Drop(moving, target, id => file(target, id));
                Groups.FirstOrDefault(group => group.WorkItemId == target)?.Expand();
            };
        }
        List<string> leaving = [.. sessions.Where(workItemOf.ContainsKey)];
        return _unfileSession is not { } unfile || leaving.Count == 0 ? null : () => Drop(leaving, null, id => unfile(workItemOf[id], id));
    }

    void Drop(IReadOnlyList<string> sessions, string? workItem, Func<string, Task<bool>> send) {
        if (_disposables.IsDisposed) return;
        var workItemOf = WorkItemOf;
        var drop = ++_drops;
        foreach (var session in sessions) {
            if (!_dropped.ContainsKey(session)) _acceptedDrops.Remove(session);
            _dropNumbers[session] = drop;
            _dropped[session] = workItem;
            if (workItem is null && workItemOf.TryGetValue(session, out var left)) _unfiledFrom[session] = left;
            else _unfiledFrom.Remove(session);
        }
        ClearMarks();
        ApplyWorkItems();
        foreach (var session in sessions) _ = SettleDropAsync(session, workItem, _unfiledFrom.GetValueOrDefault(session), drop, send(session));
    }

    async Task SettleDropAsync(string session, string? workItem, string? left, int drop, Task<bool> sent) {
        var accepted = await sent;
        if (_disposables.IsDisposed) return;
        if (accepted) {
            _acceptedDrops[session] = (workItem, left);
            return;
        }
        _notifier?.Notify(workItem is null ? "Couldn't remove the session from the work item" : "Couldn't move the session");
        if (_dropNumbers.GetValueOrDefault(session) != drop || !_dropped.ContainsKey(session)) return;
        _dropped.Remove(session);
        _unfiledFrom.Remove(session);
        if (_acceptedDrops.TryGetValue(session, out var previous)) {
            _dropped[session] = previous.WorkItem;
            if (previous.Left is { } from) _unfiledFrom[session] = from;
        }
        ApplyWorkItems();
    }

    // From every open work item read, not only the recent ones the rail shows.
    bool IsFiled(string sessionId) =>
        _dropped.TryGetValue(sessionId, out var dropped) ? dropped is not null : _read.Any(item => item.PartBySession.ContainsKey(sessionId));

    async Task ConvertToWorkItemAsync(AgentRow row) {
        var session = row.SessionId!;
        var created = await _createWorkItem!(session, row.Title!);
        if (_disposables.IsDisposed) return;
        if (created is null) {
            _notifier?.Notify("Couldn't convert the session to a work item");
            return;
        }
        _dropNumbers.Remove(session);
        _dropped[session] = created;
        _acceptedDrops[session] = (created, null);
        _openWorkItems.Add(WorkItemKey(created));
    }

    // The field clears at once; a refused title comes back unless another is already being typed.
    async Task CreateWorkItemAsync() {
        // The picked project, not the shown one: the list lags a pick until its sessions land.
        if (_createProjectWorkItem is not { } create || _project is not { } project) return;
        var title = NewWorkItemTitle.Trim();
        var workingDirectory = NewWorkItemDirectory;
        NewWorkItemTitle = "";
        NewWorkItemDirectory = null;
        var created = await create(project.Id, title, workingDirectory);
        if (_disposables.IsDisposed) return;
        if (created is null) {
            _notifier?.Notify("Couldn't create the work item");
            if (NewWorkItemTitle.Length == 0) {
                NewWorkItemTitle = title;
                NewWorkItemDirectory ??= workingDirectory;
            }
            return;
        }
        _created = [.. _created.Where(id => id != created).Append(created).TakeLast(CreatedKept)];
        Persist();
        ApplyWorkItems();
        _openWorkItem?.Invoke(created);
    }

    // Enough for every work item still waiting on its first session.
    const int CreatedKept = 20;
    List<string> _created;

    List<RailSessionViewModel> ShownRows() =>
        [.. Groups.Where(group => group.IsExpanded).SelectMany(group => group.Sessions)];

    void SetRemoved(IEnumerable<string> ids, bool persist) {
        if (_disposables.IsDisposed) return;
        _removed = new HashSet<string>(ids, StringComparer.Ordinal);
        Refilter();
        ApplyWorkItems();
        this.RaisePropertyChanged(nameof(HasRemoved));
        this.RaisePropertyChanged(nameof(RestoreRemovedText));
        RaiseFilters();
        if (persist) Persist();
    }

    void Persist() {
        if (!_applying) _persist?.Invoke(Preferences);
    }

    internal static string WorkItemKey(string workItemId) => $"workitem:{workItemId}";

    static bool IsWorkItemKey(string key) => key.StartsWith("workitem:", StringComparison.Ordinal);

    // A session the rail has never shown, started moments ago and not part of a bulk load, fades in once.
    void NoteArrivals(IChangeSet<AgentRow, string> changes) {
        var now = _time.GetUtcNow();
        lock (_arrivals) {
            var settled = _seen.Count > 0;
            var fresh = changes.Where(change => change.Reason == ChangeReason.Add && !Seen(change.Current)).Select(change => change.Current).ToList();
            foreach (var change in changes) {
                _seen.Add(change.Current.Id);
                if (change.Current.SessionId is { } id) _seen.Add(id);
            }
            if (!settled || fresh.Count > MaxArrivals) return;
            foreach (var row in fresh)
                if (now.UtcDateTime - RailSessionViewModel.AsUtc(row.CreatedAt) < StartedWithin) _arrivals[row.Key] = now;
        }

        bool Seen(AgentRow row) => _seen.Contains(row.Id) || row.SessionId is { } id && _seen.Contains(id);
    }

    /// True once for a row that just arrived, for its view to fade it in.
    public bool TakeArrival(string key) {
        var now = _time.GetUtcNow();
        lock (_arrivals) return _arrivals.Remove(key, out var at) && now - at < ArrivalWindow;
    }

    /// Settles the work items shown, and the session each holds, after a read, the project, a removal or a drop moved.
    void ApplyWorkItems() {
        IReadOnlyList<RailWorkItem> read = !OffersWorkItem || _readProject != _shownProject?.Id ? [] : _read;
        // Ahead of the work item map, or a removed item's sessions flash into the sessions section.
        var hidden = read.Where(item => _removed.Contains(WorkItemKey(item.Id))).SelectMany(item => Listed(item).Sessions)
            .Select(session => session.SessionId).ToFrozenSet(StringComparer.Ordinal);
        if (!hidden.SetEquals(_hiddenByWorkItem)) {
            _hiddenByWorkItem = hidden;
            Refilter();
        }
        IReadOnlyList<RailWorkItem> listed = [.. read.Where(item => !_removed.Contains(WorkItemKey(item.Id)))
            .Select(Listed).Where(item => item.Sessions.Count > 0 || CreatedByViewer(item) || ShowsTeamWorkItems)
            .OrderByDescending(item => item.LastActivityAt ?? item.CreatedAt)];
        _workItemsNotShown = listed.Count > WorkItemsShown;
        IReadOnlyList<RailWorkItem> items = [.. listed.Take(WorkItemsShown)
            .Select(item => _retitled.TryGetValue(item.Id, out var title) ? item with { Title = title } : item)];
        // In a joined project only the viewer's own sessions sit under a work item; a teammate's stays among the sessions.
        var workItemOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items)
            foreach (var session in item.Sessions) workItemOf.TryAdd(session.SessionId, item.Id);
        foreach (var (session, workItem) in _dropped) {
            workItemOf.Remove(session);
            if (workItem is not null && items.Any(item => item.Id == workItem)) workItemOf[session] = workItem;
        }
        _workItemOf.OnNext(workItemOf.ToFrozenDictionary(StringComparer.Ordinal));
        _sessions?.Include(items.SelectMany(item => item.Latest)
            .DistinctBy(entry => entry.Key).ToFrozenDictionary(StringComparer.Ordinal));
        _workItems.EditDiff(items, (a, b) => a == b);
        // A new comparer clears and re-adds every group, so it goes out only when the order moved.
        var order = items.Select(item => WorkItemKey(item.Id)).ToList();
        if (!order.SequenceEqual(_workItemOrder)) {
            _workItemOrder = order;
            _workItemComparer.OnNext(WorkItemComparer(order));
        }
        this.RaisePropertyChanged(nameof(OffersWorkItem));
        this.RaisePropertyChanged(nameof(OffersCreateWorkItem));
        this.RaisePropertyChanged(nameof(ShowsWorkItems));
        this.RaisePropertyChanged(nameof(ShowsViewAllWorkItems));
    }

    bool ShowsTeamWorkItems => _shownProject is { Joined: false } && _shownScope == RailScope.Team;

    RailWorkItem Listed(RailWorkItem item) => ShowsTeamWorkItems ? item : item.OwnedBy(_viewerIds);

    const int WorkItemsShown = 5;

    // A server that doesn't say who created a work item leaves only the ones made from this rail.
    bool CreatedByViewer(RailWorkItem item) =>
        item.CreatedBy is { } creator ? _viewerIds.Contains(creator) : _created.Contains(item.Id);

    void Refilter() {
        _workItemRowFilter.OnNext(RowFilter(project: null));
        _stateFilter.OnNext(StateFilter());
    }

    Func<AgentRow, bool> RowFilter(RailProject? project) {
        var selected = _openSessionKey;
        var removed = _removed.ToFrozenSet(StringComparer.Ordinal);
        var hidden = _hiddenByWorkItem;
        return row => RailSessionViewModel.SelectionKey(row) == selected
            || (!(SessionIds.Canonical(row.SessionId) is { } id && removed.Contains(id)) && !(row.SessionId is { } session && hidden.Contains(session))
                && (project is null || project.Holds(row)));
    }

    Func<AgentRow, bool> StateFilter() {
        var all = RowFilter(_shownProject);
        var state = _state;
        var selected = _openSessionKey;
        IReadOnlySet<string>? shown = _hiddenHarnesses.Count == 0 ? null
            : Harnesses.Where(IsShown).SelectMany(h => h.Vendors).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        return row => all(row) && Admits(state, shown, row, selected);
    }

    /// The listed copy of a remembered project, or all projects once a read no longer lists it.
    RailProject? Current(RailProject? project) =>
        project is null || _projects is null ? project : _projects.FirstOrDefault(p => p.Id == project.Id);

    static IReadOnlyList<RailProjectOption> Options(IReadOnlyList<RailProject>? projects, RailProject? current, IReadOnlyList<AgentRow> working) =>
        projects is null ? [] : [.. projects.OrderByDescending(p => p.Joined).Select(p => new RailProjectOption(p, p.Id == current?.Id, working.Any(p.Holds)))];

    /// A row the workspace is on is always shown, whatever the filters say. A null harness set shows
    /// every vendor, one this build has never heard of included; a narrowed one shows only its own.
    internal static bool Admits(RailState state, IReadOnlySet<string>? shownHarnesses, AgentRow row, string? selectedKey) =>
        RailSessionViewModel.SelectionKey(row) == selectedKey || (StateMatches(state, row) && (shownHarnesses is null || shownHarnesses.Contains(row.Vendor)));

    static bool StateMatches(RailState state, AgentRow row) => state switch {
        RailState.Live => !row.IsEndedSession,
        RailState.Ended => row.IsEndedSession,
        _ => true,
    };

    string GroupKeyOf(AgentRow row) => GroupKey(row, _grouping, _time.LocalTimeZone);

    internal static string GroupKey(AgentRow row, RailGrouping grouping, TimeZoneInfo zone) => grouping switch {
        RailGrouping.Repository => row.RepoGroupKey,
        // Invariant: a Buddhist or Hijri culture would write its own year into a key the label parses
        // back as Gregorian and the preferences persist.
        RailGrouping.Date => $"day:{LocalDay(row.LastActivityAt ?? row.CreatedAt, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
        RailGrouping.Status => $"status:{StatusBucket(row)}",
        _ => "all",
    };

    /// Waiting on you, Running, Failed, Ended: the order the status groups keep.
    static int StatusBucket(AgentRow row) {
        if (row.IsEndedSession) return 3;
        if (row.Status == "Failed") return 2;
        return AgentAttention.NeedsAttention(row) ? 0 : 1;
    }

    string LabelFor(string key, RailGrouping grouping, IGroup<AgentRow, string, string>? group = null) => grouping switch {
        // Rows in one repository group share RepoGroupLabel by construction — any member names it.
        RailGrouping.Repository => group?.Cache.Items[0].RepoGroupLabel ?? key,
        RailGrouping.Date => DayLabel(key),
        RailGrouping.Status => key switch {
            "status:0" => "Waiting on you",
            "status:1" => "Running",
            "status:2" => "Failed",
            _ => "Ended",
        },
        _ => "",
    };

    void QualifyRepositoryLabels() {
        var repositories = _sessionGroupsSource.Where(g => g.Kind == RailGrouping.Repository).ToList();
        var shown = RailGroupLabels.Disambiguate([.. repositories.Select(g => (g.Key, g.BaseLabel))]);
        foreach (var group in repositories) group.Relabel(shown[group.Key], qualified: true);
    }

    void UpdateGroupSectionStarts() {
        for (var i = 0; i < _sessionGroupsSource.Count; i++) {
            var group = _sessionGroupsSource[i];
            group.IsSectionStart = i > 0
                && group.Kind == RailGrouping.Repository
                && GroupTier(_sessionGroupsSource[i - 1]) != GroupTier(group);
        }
    }

    string DayLabel(string key) =>
        DateOnly.TryParseExact(key["day:".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? DayLabel(day, _today) : key;

    internal static string DayLabel(DateOnly day, DateOnly today) {
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        return day.ToString("ddd d MMM", CultureInfo.InvariantCulture);
    }

    DateOnly LocalDay(DateTimeOffset instant) => LocalDay(instant.UtcDateTime, _time.LocalTimeZone);

    static DateOnly LocalDay(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    /// Needs you puts attention first whatever the direction; the direction orders last updated
    /// within each rank.
    internal static IComparer<RailSessionViewModel> RowComparer(RailSort sort, bool descending) =>
        Comparer<RailSessionViewModel>.Create((a, b) => {
            if (sort == RailSort.NeedsYou) {
                var rank = AttentionRank(a).CompareTo(AttentionRank(b));
                if (rank != 0) return rank;
            }
            var order = sort switch {
                RailSort.Created => a.CreatedAt.CompareTo(b.CreatedAt),
                RailSort.Title => StringComparer.OrdinalIgnoreCase.Compare(a.Primary, b.Primary),
                _ => (a.LastActivityAt ?? a.CreatedAt).CompareTo(b.LastActivityAt ?? b.CreatedAt),
            };
            if (descending) order = -order;
            if (order != 0) return order;
            var id = StringComparer.Ordinal.Compare(a.Id, b.Id);
            return id != 0 ? id : StringComparer.Ordinal.Compare(a.Key, b.Key);
        });

    /// Lower ranks first under Needs you: a question, an answer, or a prompt waiting on the user;
    /// then a session the user must recover, even once ended; then everything else, which the
    /// direction orders by last updated. A Resuming row keeps the input wait of its last snapshot,
    /// so only a live Idle or Working row's wait counts.
    internal static int AttentionRank(RailSessionViewModel row) => row.Status.Kind switch {
        AgentStatusKind.NeedsYou or AgentStatusKind.Answer => 0,
        AgentStatusKind.Idle or AgentStatusKind.Working when AgentAttention.WaitsOnUser(row.Row) => 0,
        AgentStatusKind.Failed or AgentStatusKind.DaemonDown or AgentStatusKind.Interrupted => 1,
        _ => 2,
    };

    /// Repositories, then folders, then "No repository", each by name; days newest first (oldest first
    /// when ascending chronologically); statuses fixed. The sort orders rows, never repository groups:
    /// a group ranked by its sessions jumps every time one of them moves.
    internal static IComparer<RailGroupViewModel> GroupComparer(RailGrouping grouping, RailSort sort = RailSort.LastUpdated, bool descending = true) =>
        Comparer<RailGroupViewModel>.Create((a, b) => grouping switch {
            RailGrouping.Repository => CompareRepositories(a, b),
            RailGrouping.Date => sort is RailSort.LastUpdated or RailSort.Created && !descending
                ? string.CompareOrdinal(a.Key, b.Key)
                : string.CompareOrdinal(b.Key, a.Key),
            _ => string.CompareOrdinal(a.Key, b.Key),
        });

    static IComparer<RailGroupViewModel> WorkItemComparer(IReadOnlyList<string> order) {
        var at = order.Select((key, index) => (key, index)).ToFrozenDictionary(entry => entry.key, entry => entry.index, StringComparer.Ordinal);
        return Comparer<RailGroupViewModel>.Create((a, b) => at.GetValueOrDefault(a.Key).CompareTo(at.GetValueOrDefault(b.Key)));
    }

    static int GroupTier(RailGroupViewModel group) =>
        group.IsNoRepository ? 2 : group.IsFolder ? 1 : 0;

    static int CompareRepositories(RailGroupViewModel a, RailGroupViewModel b) {
        var byTier = GroupTier(a).CompareTo(GroupTier(b));
        if (byTier != 0) return byTier;
        // BaseLabel, not the qualified label, which changes as groups come and go. Groups sharing one
        // stay side by side in key order, their folder path's order.
        var byLabel = StringComparer.OrdinalIgnoreCase.Compare(a.BaseLabel, b.BaseLabel);
        return byLabel != 0 ? byLabel : string.CompareOrdinal(a.Key, b.Key);
    }

    /// A quit keeps driving the setters and commands after this, so each one ignores a disposed rail.
    public void Dispose() {
        _renaming?.Dispose();
        _disposables.Dispose();
    }
}
