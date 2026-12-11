using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemsPage;

public sealed class WorkItemsPageViewModel : ReactiveObject, IPage {
    const int MaxPeopleShown = 3;

    readonly CompositeDisposable _disposables = new();
    IReadOnlyList<RailWorkItem> _workItems = [];
    IReadOnlySet<string> _viewerIds = FrozenSet<string>.Empty;
    string? _loadProblem;

    public WorkItemsPageViewModel(
        IObservable<(RailProject? Project, RailWorkItems? Read)> workItems,
        IObservable<RailScope> scope,
        IObservable<IReadOnlySet<string>> viewerIds,
        Action<string> openWorkItem) {
        OpenWorkItemCommand = ReactiveCommand.Create<WorkItemsPageRow>(row => openWorkItem(row.WorkItemId)).DisposeWith(_disposables);
        viewerIds.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(OnViewerIdsChanged).DisposeWith(_disposables);
        scope.DistinctUntilChanged().ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(OnScopeChanged).DisposeWith(_disposables);
        workItems.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(OnWorkItemsRead).DisposeWith(_disposables);
    }

    public PageKey Key => PageKey.WorkItems;

    public ObservableCollection<WorkItemsPageGroup> Groups { get; } = [];
    public ObservableCollection<PageFilterOption> Owners { get; } = [PageFilterOption.AnyOwner, PageFilterOption.CurrentUser];

    string _heading = "Work items";
    public string Heading { get => _heading; private set => this.RaiseAndSetIfChanged(ref _heading, value); }

    string _count = "";
    public string Count { get => _count; private set => this.RaiseAndSetIfChanged(ref _count, value); }

    string? _message = "Loading…";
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
            ApplyFilters();
        }
    }

    public ReactiveCommand<WorkItemsPageRow, Unit> OpenWorkItemCommand { get; }

    public void Dispose() => _disposables.Dispose();

    void OnViewerIdsChanged(IReadOnlySet<string> viewerIds) {
        _viewerIds = viewerIds;
        ApplyFilters();
    }

    void OnScopeChanged(RailScope scope) {
        this.RaiseAndSetIfChanged(ref _owner, scope == RailScope.Mine ? PageFilterOption.CurrentUser : PageFilterOption.AnyOwner, nameof(Owner));
        ApplyFilters();
    }

    void OnWorkItemsRead((RailProject? Project, RailWorkItems? Read) next) {
        if (_disposables.IsDisposed) return;
        Heading = next.Project is null ? "Work items" : $"Work items · {next.Project.Name}";
        _workItems = next.Read?.Items ?? [];
        AddOwnerOptions();
        _loadProblem = next.Project is null ? "Pick a project to see its work items"
            : next.Read is null ? "Couldn't load work items"
            : !next.Read.Available ? "This server has no work items"
            : null;
        ApplyFilters();
    }

    // Options grow from the items read and never shrink, so a picked option stays in its list.
    void AddOwnerOptions() {
        foreach (var person in _workItems.SelectMany(item => item.People))
            if (!_viewerIds.Contains(person.UserId) && Owners.All(option => option.Key != person.UserId))
                Owners.Add(new(person.UserId, person.Name ?? person.UserId));
    }

    void ApplyFilters() {
        var shown = _workItems.Where(IsMatch).ToList();
        Groups.Clear();
        foreach (var status in shown.Select(item => item.Status).Distinct().Order()) {
            var group = new WorkItemsPageGroup(status);
            foreach (var item in shown.Where(item => item.Status == status)) group.Rows.Add(CreateRow(item));
            Groups.Add(group);
        }
        Count = shown.Count == _workItems.Count ? $"{_workItems.Count} open" : $"{shown.Count} of {_workItems.Count} open";
        Message = _loadProblem ?? (shown.Count > 0 ? null : _workItems.Count > 0 ? "No work items match" : "No open work items");
    }

    bool IsMatch(RailWorkItem item) {
        var people = item.People;
        var excludedByOwner = _owner == PageFilterOption.CurrentUser ? !people.Any(person => _viewerIds.Contains(person.UserId))
            : _owner.Key is { } ownerId && people.All(person => person.UserId != ownerId);
        if (excludedByOwner) return false;

        var query = _search.Trim();
        return query.Length == 0
            || item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || people.Any(person => person.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }

    static WorkItemsPageRow CreateRow(RailWorkItem item) {
        var sessionCount = item.PartBySession.Count;
        var sessions = sessionCount == 1 ? "1 session" : $"{sessionCount} sessions";
        var people = item.People.Take(MaxPeopleShown)
            .Select(person => new WorkItemsPageRowPerson(person.Name ?? person.UserId, RailSessionViewModel.Initials(person.Name), person.AvatarUrl))
            .ToList();
        return new() {
            WorkItemId = item.Id,
            Title = item.Title,
            Subtitle = item.PartsTotal == 0 ? sessions : $"{item.PartsDone} of {item.PartsTotal} parts · {sessions}",
            Status = item.Status,
            People = people,
        };
    }
}
