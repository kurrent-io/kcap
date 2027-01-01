using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.SessionsPage;

/// The owner filter is applied by the server; search and the work item filter only narrow the rows already read.
public sealed class SessionsPageViewModel : ReactiveObject, IPage {
    public const int PageSize = 20;

    public static readonly PageFilterOption AnyWorkItem = new(null, "Any") { IsFixed = true };
    public static readonly PageFilterOption NoWorkItem = new("-", "None") { IsFixed = true };

    readonly CompositeDisposable _disposables = new();
    readonly IServerSessionsService _sessions;
    readonly TimeProvider _time;
    readonly HashSet<string> _loadedSessionIds = new(StringComparer.Ordinal);
    readonly List<(RepoSessionDto Session, SessionsPageRow Row)> _loadedRows = [];
    IReadOnlySet<string> _viewerIds = FrozenSet<string>.Empty;
    RailProject? _project;
    int _nextOffset;
    int _totalCount;
    // Bumped on every reload, so a read still in flight from before it is dropped.
    int _loadGeneration;
    bool _lastLoadFailed;

    public SessionsPageViewModel(
        IServerSessionsService sessions,
        IObservable<(RailScope Scope, RailProject? Project)> filter,
        TimeProvider time,
        Action<string> openSession) {
        _sessions = sessions;
        _time = time;
        ShowMoreCommand = ReactiveCommand.CreateFromTask(LoadNextPageAsync,
            this.WhenAnyValue(x => x.CanShowMore, x => x.IsLoading, (canShowMore, isLoading) => canShowMore && !isLoading)).DisposeWith(_disposables);
        OpenSessionCommand = ReactiveCommand.Create<SessionsPageRow>(row => openSession(row.SessionId)).DisposeWith(_disposables);
        sessions.ViewerIds.Subscribe(ids => _viewerIds = ids).DisposeWith(_disposables);
        filter.DistinctUntilChanged().Subscribe(OnFilterChanged).DisposeWith(_disposables);
        sessions.ViewerUserId.Where(id => id is not null).DistinctUntilChanged().Skip(1)
            .ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(_ => OnAccountChanged()).DisposeWith(_disposables);
    }

    public PageKey Key => PageKey.Sessions;

    public ObservableCollection<SessionsPageDateSection> DateSections { get; } = [];
    public ObservableCollection<PageFilterOption> Owners { get; } = [PageFilterOption.AnyOwner, PageFilterOption.CurrentUser];
    public ObservableCollection<PageFilterOption> WorkItems { get; } = [AnyWorkItem, NoWorkItem];

    string _heading = "Sessions";
    public string Heading { get => _heading; private set => this.RaiseAndSetIfChanged(ref _heading, value); }

    string _count = "";
    public string Count { get => _count; private set => this.RaiseAndSetIfChanged(ref _count, value); }

    bool _isLoading;
    public bool IsLoading { get => _isLoading; private set => this.RaiseAndSetIfChanged(ref _isLoading, value); }

    bool _canShowMore;
    public bool CanShowMore { get => _canShowMore; private set => this.RaiseAndSetIfChanged(ref _canShowMore, value); }

    string? _message;
    public string? Message { get => _message; private set => this.RaiseAndSetIfChanged(ref _message, value); }

    string _search = "";
    public string Search {
        get => _search;
        set {
            if (_search == (value ?? "")) return;
            this.RaiseAndSetIfChanged(ref _search, value ?? "");
            ApplyFilters();
        }
    }

    PageFilterOption _owner = PageFilterOption.AnyOwner;
    public PageFilterOption Owner {
        get => _owner;
        set {
            if (value is null || value == _owner) return;
            this.RaiseAndSetIfChanged(ref _owner, value);
            Reload();
        }
    }

    PageFilterOption _workItem = AnyWorkItem;
    public PageFilterOption WorkItem {
        get => _workItem;
        set {
            if (value is null || value == _workItem) return;
            this.RaiseAndSetIfChanged(ref _workItem, value);
            ApplyFilters();
        }
    }

    public ReactiveCommand<Unit, Unit> ShowMoreCommand { get; }
    public ReactiveCommand<SessionsPageRow, Unit> OpenSessionCommand { get; }

    public void Dispose() => _disposables.Dispose();

    bool IsFiltered => _search.Trim().Length > 0 || _workItem.Key is not null;

    void OnFilterChanged((RailScope Scope, RailProject? Project) filter) {
        if (filter.Project?.Id != _project?.Id) ResetWorkItems();
        _project = filter.Project;
        this.RaiseAndSetIfChanged(ref _owner, filter.Scope == RailScope.Mine ? PageFilterOption.CurrentUser : PageFilterOption.AnyOwner, nameof(Owner));
        Heading = _project is null ? "Sessions" : $"Sessions · {_project.Name}";
        Reload();
    }

    void OnAccountChanged() {
        ResetWorkItems();
        if (_owner != PageFilterOption.CurrentUser) this.RaiseAndSetIfChanged(ref _owner, PageFilterOption.AnyOwner, nameof(Owner));
        while (Owners.Count > 2) Owners.RemoveAt(Owners.Count - 1);
        Reload();
    }

    void ResetWorkItems() {
        WorkItems.Clear();
        WorkItems.Add(AnyWorkItem);
        WorkItems.Add(NoWorkItem);
        this.RaiseAndSetIfChanged(ref _workItem, AnyWorkItem, nameof(WorkItem));
    }

    void Reload() {
        _loadGeneration++;
        _nextOffset = 0;
        _totalCount = 0;
        Count = "";
        _loadedSessionIds.Clear();
        _loadedRows.Clear();
        DateSections.Clear();
        CanShowMore = false;
        _ = LoadNextPageAsync();
    }

    async Task LoadNextPageAsync() {
        var generation = _loadGeneration;
        IsLoading = true;
        Message = null;
        var page = await _sessions.ReadPageAsync(new("all", _owner.Key, PageSize, _nextOffset, _project?.Id), CancellationToken.None);
        if (generation != _loadGeneration || _disposables.IsDisposed) return;
        IsLoading = false;
        _lastLoadFailed = page.Rows is null;
        if (page.Rows is not { } sessions) {
            Message = "Couldn't load sessions";
            // Show more stays, as the way to ask again.
            CanShowMore = true;
            return;
        }

        _nextOffset += PageSize;
        _totalCount = page.Total;
        var now = _time.GetUtcNow();
        foreach (var session in sessions) {
            if (!_loadedSessionIds.Add(session.SessionId)) continue;
            var agent = AgentRow.FromServer(session, hostedPresentation: false);
            var row = CreateRow(session, agent, now);
            _loadedRows.Add((session, row));
            AddFilterOptions(session, agent);
            if (IsMatch(session, row)) AddToDateSection(session, row, now);
        }
        CanShowMore = sessions.Length == PageSize && _nextOffset < page.Total && _nextOffset <= ServerSessionsService.OffsetCap;
        UpdateSummary();
    }

    void ApplyFilters() {
        DateSections.Clear();
        var now = _time.GetUtcNow();
        foreach (var (session, row) in _loadedRows)
            if (IsMatch(session, row)) AddToDateSection(session, row, now);
        UpdateSummary();
    }

    void UpdateSummary() {
        var shownCount = DateSections.Sum(section => section.Rows.Count);
        Count = IsFiltered ? $"{shownCount} of {_loadedRows.Count} loaded"
            : _totalCount == 1 ? "1 session"
            : $"{_totalCount} sessions";
        if (_lastLoadFailed || IsLoading) return;
        Message = shownCount > 0 ? null : _loadedRows.Count > 0 ? "No sessions match" : "No sessions yet";
    }

    bool IsMatch(RepoSessionDto session, SessionsPageRow row) {
        var workItemId = session.WorkItem?.WorkItemId;
        var excludedByWorkItem = _workItem.Key == NoWorkItem.Key ? workItemId is not null
            : _workItem.Key is { } selectedId && workItemId != selectedId;
        if (excludedByWorkItem) return false;

        var query = _search.Trim();
        if (query.Length == 0) return true;
        // The session's own owner: a row leaves the name off the viewer's sessions.
        string?[] searchableText = [row.Title, row.Subtitle, session.Owner?.DisplayName, session.Owner?.Username];
        return searchableText.Any(text => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }

    // Options grow from the rows read and never shrink, so a picked option stays in its list.
    void AddFilterOptions(RepoSessionDto session, AgentRow agent) {
        if (agent.OwnerUserId is { } ownerId && !_viewerIds.Contains(ownerId) && Owners.All(option => option.Key != ownerId))
            Owners.Add(new(ownerId, agent.OwnerName ?? ownerId));
        if (session.WorkItem is { WorkItemId: { } workItemId, Title: { } title } && WorkItems.All(option => option.Key != workItemId))
            WorkItems.Add(new(workItemId, title));
    }

    void AddToDateSection(RepoSessionDto session, SessionsPageRow row, DateTimeOffset now) {
        var timeZone = _time.LocalTimeZone;
        var label = GetDateSectionLabel(
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(GetLastActiveTime(session), timeZone).DateTime),
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime));
        if (DateSections.Count == 0 || DateSections[^1].Label != label) DateSections.Add(new(label));
        DateSections[^1].Rows.Add(row);
    }

    SessionsPageRow CreateRow(RepoSessionDto session, AgentRow agent, DateTimeOffset now) {
        string?[] subtitleParts = [session.Repo?.Name, session.WorkItem?.Title, session.WorkItem?.Part?.Title];
        var isViewersOwn = agent.OwnerUserId is { } ownerId && _viewerIds.Contains(ownerId);
        var ownerName = isViewersOwn || string.IsNullOrWhiteSpace(agent.OwnerName) ? null : agent.OwnerName;
        return new(
            SessionId: session.SessionId,
            Title: agent.Title is { Length: > 0 } title ? title : RailSessionViewModel.UntitledLabel,
            Subtitle: string.Join(" · ", subtitleParts.Where(part => !string.IsNullOrEmpty(part))),
            LastActiveText: RelativeTime.Ago(GetLastActiveTime(session), now, _time.LocalTimeZone),
            Status: SessionStatusDots.ForRow(agent, pending: false),
            Vendor: string.IsNullOrEmpty(agent.Vendor) ? null : agent.Vendor,
            OwnerName: ownerName,
            OwnerInitials: RailSessionViewModel.Initials(ownerName),
            OwnerAvatarUrl: ownerName is null || string.IsNullOrEmpty(agent.OwnerAvatarUrl) ? null : agent.OwnerAvatarUrl);
    }

    static DateTimeOffset GetLastActiveTime(RepoSessionDto session) => session.EndedAt ?? session.LastActivityAt;

    internal static string GetDateSectionLabel(DateOnly day, DateOnly today) {
        if (day >= today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        if (day >= today.AddDays(-7)) return "Previous 7 days";
        if (day >= today.AddDays(-30)) return "Previous 30 days";
        return day.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
    }
}
