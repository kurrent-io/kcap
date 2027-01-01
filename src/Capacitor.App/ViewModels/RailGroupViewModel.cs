using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.Cli.Core.PullRequests;
using DynamicData;
using DynamicData.Binding;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One rail group and its sessions: an open work item of the picked project, or a repository, a day, a status or
/// the single headerless group of an ungrouped rail. Streams arrive on the UI thread from the rail root.
public sealed class RailGroupViewModel : ReactiveObject, IDisposable {
    public string Key { get; }
    public RailGrouping Kind { get; }
    readonly string _rootDisplay;
    /// The repository key in a form worth showing a user, for the header tooltip; the label elsewhere.
    public string RootDisplay => Kind == RailGrouping.Repository ? _rootDisplay : Label;
    string _label;
    /// The label before another group with the same name made the rail qualify it.
    internal string BaseLabel { get; private set; }
    public string Label { get => _label; private set => this.RaiseAndSetIfChanged(ref _label, value); }
    /// The <c>owner/</c> part of a repository's name, drawn quieter than the repository itself.
    public string OwnerPrefix => Kind == RailGrouping.Repository && !IsFolder && !IsNoRepository && _label.LastIndexOf('/') is > 0 and var slash
        ? _label[..(slash + 1)] : "";
    public string PrimaryLabel => _label[OwnerPrefix.Length..];
    readonly ObservableAsPropertyHelper<string?> _liveText;
    /// How many sessions a folded group hides that are still running; null with none, or while it shows them.
    public string? LiveText => _liveText.Value;
    public bool ShowsHeader => !IsWorkItem && Kind != RailGrouping.None;
    /// True whenever the group draws a parent header above its sessions (work items and grouped sessions).
    public bool HasHeader => IsWorkItem || ShowsHeader;
    public bool IsWorkItem => WorkItemId is not null;
    readonly ObservableAsPropertyHelper<bool> _hasSessions;
    /// True while the group currently lists at least one session, so empty work items do not show a dead disclosure chevron.
    public bool HasSessions => _hasSessions.Value;
    public string? WorkItemId { get; }

    SessionTitleEditorViewModel? _titleEditor;
    /// Set while the title is being renamed in place.
    public SessionTitleEditorViewModel? TitleEditor { get => _titleEditor; internal set => this.RaiseAndSetIfChanged(ref _titleEditor, value); }
    readonly ObservableAsPropertyHelper<bool> _isSelected;
    public bool IsSelected => _isSelected.Value;
    int _partsDone;
    public int PartsDone { get => _partsDone; private set => this.RaiseAndSetIfChanged(ref _partsDone, value); }
    int _partsTotal;
    public int PartsTotal { get => _partsTotal; private set => this.RaiseAndSetIfChanged(ref _partsTotal, value); }
    public bool IsNoRepository { get; }
    /// Grouped by its folder rather than by a repository's remote, so the header must not read as one.
    public bool IsFolder => Kind == RailGrouping.Repository && !IsNoRepository && !Key.StartsWith("repo:", StringComparison.Ordinal);
    /// Marks the first group of a new repository-rail tier (e.g. first Folder after Repositories, or No repository).
    public bool IsSectionStart {
        get;
        internal set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(SectionTitle));
            this.RaisePropertyChanged(nameof(HasSectionTitle));
            this.RaisePropertyChanged(nameof(TitlesSection));
            this.RaisePropertyChanged(nameof(ShowsSectionDivider));
        }
    }
    /// Names the Folders tier on the rule above its first group.
    public string SectionTitle => IsSectionStart && IsFolder ? "Folders" : "";
    public bool HasSectionTitle => SectionTitle.Length > 0;
    /// The No repository tier holds one group, so its header is the tier's titled rule: one break
    /// that reads like the Folders one and still folds.
    public bool TitlesSection => IsSectionStart && IsNoRepository;
    public bool ShowsSectionDivider => IsSectionStart && !TitlesSection;
    bool _isExpanded;
    public bool IsExpanded {
        get => _isExpanded;
        private set => this.RaiseAndSetIfChanged(ref _isExpanded, value);
    }
    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }
    public string ToggleAccessibleName => $"{(IsExpanded ? "Collapse" : "Expand")} {(IsFolder ? "folder " : "")}{Label}";
    public string Tooltip {
        get {
            if (IsWorkItem) return $"{Label}\n{PartsDone} of {PartsTotal} parts done";
            return IsFolder ? $"{RootDisplay}\nFolder, not a repository with a remote" : RootDisplay;
        }
    }

    readonly ObservableAsPropertyHelper<string?> _moreText;
    /// Counts a work item's sessions past the few shown, including the ones the rail has not listed; its page lists them all.
    public string? MoreText => _moreText.Value;

    readonly ObservableCollectionExtended<RailSessionViewModel> _sessionsSource = new();
    public ReadOnlyObservableCollection<RailSessionViewModel> Sessions { get; }
    /// Shows a session, or is a work item holding none yet; one whose sessions all sit outside the rail's rows is not listed.
    public IObservable<bool> IsListed { get; }

    readonly CompositeDisposable _disposables = new();
    readonly BehaviorSubject<RailWorkItem?> _workItem;
    readonly Action<bool> _setExpanded;

    public RailGroupViewModel(
            string key, IObservable<IChangeSet<AgentRow, string>> rows, RailGrouping kind, string label,
            IObservable<string?> selectedSessionKey, IObservable<IReadOnlySet<string>> agentsWithPending,
            IObservable<bool> remoteStale,
            Action<string> openLocal, Action<string> openRemote, TimeProvider time,
            IObservable<IReadOnlySet<string>> agentsAwaitingAnswer,
            IObservable<IReadOnlyDictionary<string, RunningWork>> agentsRunningWork,
            IObservable<IReadOnlyDictionary<string, RailPullRequestSummary>> pullRequests,
            IObservable<bool> localOnAppServer, Action<string, AgentOrigin, PullRequestSubjectDto?>? openPullRequest,
            bool isExpanded, Action<bool> setExpanded, IObservable<Unit>? ageTicks,
            Action<string>? openServer, IObservable<RailGrouping> grouping,
            IObservable<IComparer<RailSessionViewModel>> rowComparer, IObservable<RailSort> sort,
            RailWorkItem? workItem = null,
            IObservable<IReadOnlySet<string>>? suggested = null,
            IObservable<IReadOnlySet<string>>? marked = null,
            IObservable<string?>? selectedWorkItem = null, IObservable<string?>? openSessionKey = null,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null,
            IObservable<SessionModelCatalog>? models = null, ISet<string>? unreadKeys = null,
            IObservable<string?>? frontSessionKey = null) {
        Key = key;
        Kind = kind;
        WorkItemId = workItem?.Id;
        _isSelected = (selectedWorkItem ?? Observable.Return<string?>(null))
            .Select(id => id is not null && id == WorkItemId)
            .ToProperty(this, x => x.IsSelected, initialValue: false)
            .DisposeWith(_disposables);
        _label = label;
        BaseLabel = label;
        IsNoRepository = kind == RailGrouping.Repository && label == "No repository";
        _rootDisplay = kind == RailGrouping.Repository ? DisplayFor(Key, label) : label;
        _isExpanded = isExpanded;
        _setExpanded = setExpanded;
        ToggleCommand = ReactiveCommand.Create(() => SetExpanded(!IsExpanded)).DisposeWith(_disposables);
        _workItem = new BehaviorSubject<RailWorkItem?>(workItem);
        if (workItem is not null) UpdateWorkItem(workItem);

        var group = rows.AsObservableCache().DisposeWith(_disposables);
        IsListed = group.CountChanged.CombineLatest(_workItem, (count, item) => count > 0 || item?.Sessions.Count == 0).DistinctUntilChanged();
        var query = group.Connect().QueryWhenChanged().Replay(1).RefCount();
        var kept = query.CombineLatest(openSessionKey ?? selectedSessionKey, _workItem, (rows, open, item) => KeptOfWorkItem(rows.Items, item!, open))
            .Replay(1).RefCount();
        _liveText = query.Select(all => all.Items.Count(IsLive)).DistinctUntilChanged()
            .CombineLatest(this.WhenAnyValue(x => x.IsExpanded), (live, expanded) => live > 0 && !expanded ? $"{live} live" : null)
            .ToProperty(this, x => x.LiveText, initialValue: null)
            .DisposeWith(_disposables);
        _moreText = (workItem is null ? Observable.Return(0)
                : kept.CombineLatest(_workItem, (rows, item) => HiddenSessionCount(rows, item!)))
            .Select(hidden => hidden > 0 ? $"{hidden} more" : null).DistinctUntilChanged()
            .ToProperty(this, x => x.MoreText, initialValue: null)
            .DisposeWith(_disposables);
        var shown = workItem is null ? group.Connect()
            : group.Connect().Filter(kept.Select(k => (Func<AgentRow, bool>)(row => k.ContainsKey(row.Key))));
        _hasSessions = shown.QueryWhenChanged(items => items.Count > 0)
            .DistinctUntilChanged()
            .ToProperty(this, x => x.HasSessions, initialValue: false)
            .DisposeWith(_disposables);

        Sessions = new ReadOnlyObservableCollection<RailSessionViewModel>(_sessionsSource);
        var needsYou = sort.Select(key => key == RailSort.NeedsYou).DistinctUntilChanged().Replay(1).RefCount();
        shown
            .TransformWithInlineUpdate(row => new RailSessionViewModel(row, selectedSessionKey, agentsWithPending, remoteStale,
                openLocal, openRemote, time, agentsAwaitingAnswer, agentsRunningWork,
                pullRequests, localOnAppServer, openPullRequest, ageTicks, openServer, grouping, sort,
                // A remote row keeps its key and view model when its session changes, so the part follows the row's current session.
                workItem is null ? null : _workItem.CombineLatest(group.WatchValue(row.Key).StartWith(row), (item, current) =>
                    item!.PartBySession.GetValueOrDefault(current.SessionId ?? "", RailWorkItem.NoPart)).DistinctUntilChanged(),
                workItem is null ? suggested : null, marked, wakeUps, models, unreadKeys, frontSessionKey),
                (vm, row) => vm.Update(row))
            .DisposeMany()
            // A status change arrives from the pending and answer feeds, not as a row update, so the
            // Needs you order would otherwise hold a row where it was until its row next changed.
            // Only that sort reads status; choosing it re-sorts every row through the new comparer.
            .AutoRefreshOnObservable(vm => Observable.Switch(needsYou.Select(on => on
                    ? vm.WhenAnyValue(x => x.Status).Select(_ => SessionRailViewModel.AttentionRank(vm)).DistinctUntilChanged().Skip(1)
                    : Observable.Never<int>())))
            .SortAndBind(_sessionsSource, rowComparer)
            .Subscribe()
            .DisposeWith(_disposables);
        _workItem.DisposeWith(_disposables);
    }

    /// A later read of the same work item: its title, progress and the parts its sessions sit in.
    internal void UpdateWorkItem(RailWorkItem item) {
        Relabel(item.Title);
        PartsDone = item.PartsDone;
        PartsTotal = item.PartsTotal;
        this.RaisePropertyChanged(nameof(Tooltip));
        _workItem.OnNext(item);
    }

    internal void Expand() => SetExpanded(true);

    /// The rail's remembered fold for this key, applied without persisting it again.
    internal void ApplyExpanded(bool expanded) {
        if (IsExpanded == expanded) return;
        IsExpanded = expanded;
        this.RaisePropertyChanged(nameof(ToggleAccessibleName));
    }

    /// A day group's name moves with the calendar; the key does not.
    internal void Relabel(string label, bool qualified = false) {
        if (!qualified) BaseLabel = label;
        if (Label == label) return;
        Label = label;
        this.RaisePropertyChanged(nameof(OwnerPrefix));
        this.RaisePropertyChanged(nameof(PrimaryLabel));
        this.RaisePropertyChanged(nameof(RootDisplay));
        this.RaisePropertyChanged(nameof(Tooltip));
        this.RaisePropertyChanged(nameof(ToggleAccessibleName));
    }

    internal void SetExpanded(bool expanded) {
        if (IsExpanded == expanded) return;
        IsExpanded = expanded;
        _setExpanded(expanded);
        this.RaisePropertyChanged(nameof(ToggleAccessibleName));
    }

    static bool IsEnded(AgentRow row) => row.IsEndedSession || row is { Origin: AgentOrigin.Local, Status: "Completed" };

    static bool IsLive(AgentRow row) => !IsEnded(row) && row is not { Origin: AgentOrigin.Local, Status: "Failed" };

    static int HiddenSessionCount(IReadOnlyDictionary<string, AgentRow> kept, RailWorkItem item) {
        var shown = kept.Values.Select(row => row.SessionId).ToHashSet(StringComparer.Ordinal);
        return item.Sessions.Count(session => !shown.Contains(session.SessionId));
    }

    static Dictionary<string, AgentRow> KeptOfWorkItem(IEnumerable<AgentRow> rows, RailWorkItem item, string? openKey) {
        var latest = item.Latest;
        var listed = item.Sessions.Select(session => session.SessionId).ToHashSet(StringComparer.Ordinal);
        bool WasJustDropped(string id) => !listed.Contains(id);
        return rows.Where(row => row.SessionId is { } id && (latest.ContainsKey(id) || WasJustDropped(id))
                || !IsEnded(row) || RailSessionViewModel.SelectionKey(row) == openKey)
            .ToDictionary(row => row.Key, StringComparer.Ordinal);
    }

    // Key's own prefixes ("repo:", "path:", "daemon:{owner}/{daemon}:{path}") are a group identity,
    // not display text (RepoIdentity's own rule) — this is the one place that reads them anyway,
    // to turn the key into something worth a tooltip.
    static string DisplayFor(string rootPath, string label) {
        if (rootPath.StartsWith("repo:", StringComparison.Ordinal))
            return rootPath["repo:".Length..];
        if (rootPath.StartsWith("path:", StringComparison.Ordinal))
            return rootPath["path:".Length..];
        if (rootPath.StartsWith("daemon:", StringComparison.Ordinal)) {
            var rest = rootPath["daemon:".Length..]; // "{owner}/{daemon}:{path}"
            var pathAt = rest.IndexOf(':');
            var ownerDaemon = pathAt < 0 ? rest : rest[..pathAt];
            var path = pathAt < 0 ? "" : rest[(pathAt + 1)..];
            var daemon = ownerDaemon[(ownerDaemon.LastIndexOf('/') + 1)..];
            return path.Length == 0 ? label : $"{path} on {daemon}";
        }
        return rootPath;
    }

    public void Dispose() => _disposables.Dispose();
}
