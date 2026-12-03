using System.Collections.Frozen;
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

/// One rail group and its sessions: a repository, a day, a status, or the single headerless group
/// of an ungrouped rail. Streams arrive on the UI thread from the rail root.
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
    /// Leading <c>owner/</c> (or <c>host/owner/</c>) prefix for repository headers so the repo name keeps visual priority.
    public string OwnerPrefix => Kind == RailGrouping.Repository && !IsFolder && !IsNoRepository && _label.LastIndexOf('/') is > 0 and var slash
        ? _label[..(slash + 1)]
        : "";
    public bool HasOwnerPrefix => OwnerPrefix.Length > 0;
    public string PrimaryLabel => OwnerPrefix is { Length: > 0 } prefix ? _label[prefix.Length..] : _label;
    public bool IsDateGroup => Kind == RailGrouping.Date;
    public bool IsStatusGroup => Kind == RailGrouping.Status;
    public bool ShowsHeader => Kind != RailGrouping.None;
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
    internal DateTime LatestActivityAt { get; private set; }
    internal DateTime LatestCreatedAt { get; private set; }
    internal int BestAttentionRank { get; private set; } = 2;
    readonly Subject<Unit> _sortKeyChanged = new();
    internal IObservable<Unit> SortKeyChanged => _sortKeyChanged;
    bool _isExpanded;
    public bool IsExpanded {
        get => _isExpanded;
        private set => this.RaiseAndSetIfChanged(ref _isExpanded, value);
    }
    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }
    public string ToggleAccessibleName => $"{(IsExpanded ? "Collapse" : "Expand")} {(IsFolder ? "folder " : "")}{Label}{(HeaderStatus is { } status ? $", {status.AccessibleName}" : "")}";
    readonly ObservableAsPropertyHelper<AgentStatusPresentation?> _headerStatus;
    public AgentStatusPresentation? HeaderStatus => _headerStatus.Value;
    readonly ObservableAsPropertyHelper<bool> _showsHeaderBadge;
    public bool ShowsHeaderBadge => _showsHeaderBadge.Value;
    public string Tooltip {
        get {
            var root = IsFolder ? $"{RootDisplay}\nFolder, not a repository with a remote" : RootDisplay;
            if (_countSummary.Length > 0) root += $"\n{_countSummary}";
            return HeaderStatus is { } status ? $"{root}\n\n{status.Tip}" : root;
        }
    }

    readonly ObservableAsPropertyHelper<string> _countText;
    public string CountText => _countText.Value;
    string _countSummary = "";

    readonly ObservableCollectionExtended<RailSessionViewModel> _sessionsSource = new();
    public ReadOnlyObservableCollection<RailSessionViewModel> Sessions { get; }

    readonly CompositeDisposable _disposables = new();
    readonly BehaviorSubject<bool> _expanded;
    readonly Action<bool> _setExpanded;

    public RailGroupViewModel(
            IGroup<AgentRow, string, string> group, RailGrouping kind, string label,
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
            IRailSessionActions? sessionActions = null,
            IObservable<SessionModelCatalog>? models = null,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null,
            IObservable<bool>? endedListPartial = null) {
        Key = group.Key;
        Kind = kind;
        _label = label;
        BaseLabel = label;
        IsNoRepository = kind == RailGrouping.Repository && label == "No repository";
        _rootDisplay = kind == RailGrouping.Repository ? DisplayFor(Key, label) : label;
        _isExpanded = isExpanded;
        _setExpanded = setExpanded;
        _expanded = new BehaviorSubject<bool>(isExpanded).DisposeWith(_disposables);
        _disposables.Add(_sortKeyChanged);
        ToggleCommand = ReactiveCommand.Create(() => SetExpanded(!IsExpanded)).DisposeWith(_disposables);

        var initialMetrics = ComputeSortMetrics(
            group.Cache.Items,
            System.Collections.Frozen.FrozenSet<string>.Empty,
            System.Collections.Frozen.FrozenSet<string>.Empty,
            System.Collections.Frozen.FrozenDictionary<string, RunningWork>.Empty);
        LatestActivityAt = initialMetrics.LatestActivity;
        LatestCreatedAt = initialMetrics.LatestCreated;
        BestAttentionRank = initialMetrics.BestRank;

        var query = group.Cache.Connect().QueryWhenChanged().Replay(1).RefCount();
        var pendingHere = query.CombineLatest(agentsWithPending, (rows, pending) =>
                rows.Items.Where(row => pending.Contains(row.Id)).Select(row => row.Id).ToHashSet(StringComparer.Ordinal))
            .DistinctUntilChanged(EqualityComparer<HashSet<string>>.Create((a, b) => a!.SetEquals(b!)));
        var answeringHere = query.CombineLatest(agentsAwaitingAnswer, (rows, answering) =>
                rows.Items.Where(row => answering.Contains(row.Id)).Select(row => row.Id).ToHashSet(StringComparer.Ordinal))
            .DistinctUntilChanged(EqualityComparer<HashSet<string>>.Create((a, b) => a!.SetEquals(b!)));
        var workHere = query.CombineLatest(agentsRunningWork, (rows, work) =>
                rows.Items.Where(row => work.ContainsKey(row.Key))
                    .ToDictionary(row => row.Key, row => work[row.Key], StringComparer.Ordinal))
            .DistinctUntilChanged(EqualityComparer<Dictionary<string, RunningWork>>.Create((a, b) => a!.Count == b!.Count && a.All(item => b.GetValueOrDefault(item.Key) == item.Value)));
        query.CombineLatest(pendingHere, answeringHere, workHere,
                (rows, pending, answering, work) => ComputeSortMetrics(rows.Items, pending, answering, work))
            .DistinctUntilChanged()
            .Subscribe(metrics => {
                if (LatestActivityAt == metrics.LatestActivity
                    && LatestCreatedAt == metrics.LatestCreated
                    && BestAttentionRank == metrics.BestRank) return;
                LatestActivityAt = metrics.LatestActivity;
                LatestCreatedAt = metrics.LatestCreated;
                BestAttentionRank = metrics.BestRank;
                if (!_sortKeyChanged.IsDisposed) _sortKeyChanged.OnNext(Unit.Default);
            })
            .DisposeWith(_disposables);
        var wakeUpMap = wakeUps ?? Observable.Return<IReadOnlyDictionary<string, SessionWakeUps>>(FrozenDictionary<string, SessionWakeUps>.Empty);
        var wakeUpsHere = query.CombineLatest(wakeUpMap, localOnAppServer, (ageTicks ?? Observable.Empty<Unit>()).StartWith(Unit.Default), (rows, map, localReadable, _) =>
                rows.Items.Where(row => row.SessionId is { Length: > 0 } sid && (row.Origin != AgentOrigin.Local || localReadable) && map.ContainsKey(sid))
                    .ToDictionary(row => row.Key, row => WakeUpText.Fact(map[row.SessionId!], time)!, StringComparer.Ordinal))
            .DistinctUntilChanged(EqualityComparer<Dictionary<string, string>>.Create((a, b) => a!.Count == b!.Count && a.All(item => b.GetValueOrDefault(item.Key) == item.Value)));
        var header = query.CombineLatest(pendingHere, answeringHere, workHere, wakeUpsHere, _expanded,
                (rows, pending, answering, work, wakeUpFacts, visible) => visible ? null
                    : SessionStatusDots.Rollup(rows.Items, pending, answering, work, wakeUpFacts))
            .Replay(1).RefCount();
        _headerStatus = header.ToProperty(this, x => x.HeaderStatus, initialValue: null).DisposeWith(_disposables);
        _showsHeaderBadge = header.Select(status => status is not null)
            .ToProperty(this, x => x.ShowsHeaderBadge, initialValue: false).DisposeWith(_disposables);
        header.Subscribe(_ => {
            this.RaisePropertyChanged(nameof(Tooltip));
            this.RaisePropertyChanged(nameof(ToggleAccessibleName));
        }).DisposeWith(_disposables);

        var counts = query
            .CombineLatest((endedListPartial ?? Observable.Return(false)).DistinctUntilChanged(),
                (rows, partial) => CountFor(rows.Items, partial))
            .Replay(1).RefCount();
        _countText = counts.Select(count => count.Text)
            .ToProperty(this, x => x.CountText, initialValue: "")
            .DisposeWith(_disposables);
        counts.Select(count => count.Summary).DistinctUntilChanged().Subscribe(summary => {
            _countSummary = summary;
            this.RaisePropertyChanged(nameof(Tooltip));
        }).DisposeWith(_disposables);

        Sessions = new ReadOnlyObservableCollection<RailSessionViewModel>(_sessionsSource);
        var needsYou = sort.Select(key => key == RailSort.NeedsYou).DistinctUntilChanged().Replay(1).RefCount();
        group.Cache.Connect()
            .TransformWithInlineUpdate(row => new RailSessionViewModel(row, selectedSessionKey, agentsWithPending, remoteStale,
                openLocal, openRemote, time, agentsAwaitingAnswer, agentsRunningWork,
                pullRequests, localOnAppServer, openPullRequest, ageTicks, openServer, grouping, sessionActions, models, wakeUps, sort), (vm, row) => vm.Update(row))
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
    }

    internal void Expand() => SetExpanded(true);

    /// The rail's remembered fold for this key, applied without persisting it again.
    internal void ApplyExpanded(bool expanded) {
        if (IsExpanded == expanded) return;
        IsExpanded = expanded;
        _expanded.OnNext(expanded);
        this.RaisePropertyChanged(nameof(ToggleAccessibleName));
    }

    /// A day group's name moves with the calendar; the key does not.
    internal void Relabel(string label, bool qualified = false) {
        if (!qualified) BaseLabel = label;
        if (Label == label) return;
        Label = label;
        this.RaisePropertyChanged(nameof(OwnerPrefix));
        this.RaisePropertyChanged(nameof(HasOwnerPrefix));
        this.RaisePropertyChanged(nameof(PrimaryLabel));
        this.RaisePropertyChanged(nameof(RootDisplay));
        this.RaisePropertyChanged(nameof(Tooltip));
        this.RaisePropertyChanged(nameof(ToggleAccessibleName));
    }

    void SetExpanded(bool expanded) {
        if (IsExpanded == expanded) return;
        IsExpanded = expanded;
        _setExpanded(expanded);
        _expanded.OnNext(expanded);
        this.RaisePropertyChanged(nameof(ToggleAccessibleName));
    }

    /// The header shows only what is running: an ended count only grows and, while ended pages remain
    /// unloaded, covers only what is loaded. The tooltip carries both counts. A local row whose agent
    /// completed is ended, as its row and its workspace header already say.
    static (string Text, string Summary) CountFor(IEnumerable<AgentRow> rows, bool endedListPartial) {
        int live = 0, ended = 0;
        foreach (var row in rows) {
            if (row.IsEndedSession || row is { Origin: AgentOrigin.Local, Status: "Completed" }) ended++;
            else live++;
        }
        var text = live > 0 ? $"{live} live" : "";
        var parts = new List<string>(2);
        if (live > 0) parts.Add($"{live} live");
        if (ended > 0) parts.Add(endedListPartial ? $"{ended} ended loaded" : $"{ended} ended");
        return (text, string.Join(" · ", parts));
    }

    static (DateTime LatestActivity, DateTime LatestCreated, int BestRank) ComputeSortMetrics(
            IEnumerable<AgentRow> rows, IReadOnlySet<string> pending, IReadOnlySet<string> answering,
            IReadOnlyDictionary<string, RunningWork> work) {
        var latestActivity = DateTime.MinValue;
        var latestCreated = DateTime.MinValue;
        var bestRank = 2;
        foreach (var row in rows) {
            var created = row.CreatedAt;
            var activity = row.LastActivityAt ?? created;
            if (activity > latestActivity) latestActivity = activity;
            if (created > latestCreated) latestCreated = created;
            var statusKind = SessionStatusDots.ForRow(
                row,
                pending: pending.Contains(row.Id),
                answerExpected: answering.Contains(row.Id),
                work: work.GetValueOrDefault(row.Key)).Kind;
            var rank = SessionRailViewModel.AttentionRank(row, statusKind);
            if (rank < bestRank) bestRank = rank;
        }
        return (latestActivity, latestCreated, bestRank);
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
