using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Reactive;
using Capacitor.Remote.Models;
using Lucide.Avalonia;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed class WorkItemPagePart : ReactiveObject {
    readonly WorkItemPageViewModel _page;
    readonly int _pullRequestCount;
    readonly int _mergedPullRequestCount;
    readonly int _issueCount;

    internal WorkItemPagePart(
      WorkItemPartDetailDto read,
      WorkStatus status,
      ReadOnlyCollection<WorkItemPageSession> sessions,
      WorkItemPageViewModel page
    ) {
        _page = page;

        Id = read.WorkItemId;
        Title = read.Title;
        Status = status;
        Sessions = sessions;
        Links = WorkItemPageLink.From(read.Links);
        NeedsAttention = sessions.Any(page.IsWaitingOnViewer);

        IsExpanded = page.PartRows.IsExpanded(Id);
        IsNewlyAdded = page.PartRows.TakeArrival(Id);
        ExpandsWhenShown = page.PartRows.ExpandsWhenShown(Id);
        ScrollsIntoViewWhenShown = page.PartRows.TakeReveal(Id);

        CanBeBlocked = page.PartDetails.Count > 1;
        Blockers = new([.. page.ListBlockers(Id)]);

        _pullRequestCount = Links.Count(link => link.IsPullRequest);
        _mergedPullRequestCount = Links.Count(link => link.IsPullRequest && link.IsMerged);
        _issueCount = Links.Count - _pullRequestCount;

        ToggleCommand = ReactiveCommand.Create(ToggleExpanded);
        SetStatusCommand = ReactiveCommand.CreateFromTask<string>(SetStatusAsync);
    }

    public string Id { get; }

    public string Title { get; }

    public WorkStatus Status { get; }

    public LucideIconKind Icon => Status.Icon();

    public bool NeedsAttention { get; }

    public bool IsExpanded { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public bool IsNewlyAdded { get; }

    public bool ExpandsWhenShown { get; }

    public bool ScrollsIntoViewWhenShown { get; }

    public bool CanBeBlocked { get; }

    public ReadOnlyCollection<(string Id, string Title)> Blockers {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(BlockerIds));
            this.RaisePropertyChanged(nameof(BlockedByText));
        }
    }

    public ReadOnlyCollection<string> BlockerIds => new([.. Blockers.Select(blocker => blocker.Id)]);

    public string? BlockedByText => Blockers.Count > 0
        ? $"blocked by {string.Join(", ", Blockers.Select(blocker => blocker.Title))}"
        : null;

    public WorkItemPageBlockerPicker BlockerPicker => field ??= CreateBlockerPicker();

    public ReadOnlyCollection<WorkItemPageSession> Sessions { get; }

    public string SessionSummary => Sessions.Count == 1 ? "1 session" : $"{Sessions.Count} sessions";

    public ReadOnlyCollection<WorkItemPageLink> Links { get; }

    public bool HasPullRequests => _pullRequestCount > 0;

    public bool HasIssues => _issueCount > 0;

    public string PullRequestSummary => $"{_mergedPullRequestCount}/{_pullRequestCount}";

    public string IssueSummary => _issueCount.ToString(CultureInfo.InvariantCulture);

    public string LinksToolTip => JoinNonEmpty(DescribePullRequests(), DescribeIssues());

    public string TreeSummary => JoinNonEmpty(
        Sessions.Count > 0 ? SessionSummary : null,
        Links.Count > 0 ? string.Join(" ", Links.Select(link => link.DisplayKey)) : null);

    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    public ReactiveCommand<string, Unit> SetStatusCommand { get; }

    public void Expand() {
        if (!IsExpanded) SetExpanded(true);
    }

    void ToggleExpanded() => SetExpanded(!IsExpanded);

    void SetExpanded(bool expanded) {
        IsExpanded = expanded;
        _page.PartRows.SetExpanded(Id, expanded);
    }

    Task SetStatusAsync(string status) => _page.SetStatusAsync(Id, status);

    WorkItemPageBlockerPicker CreateBlockerPicker() {
        var picker = new WorkItemPageBlockerPicker(partId: Id, page: _page);
        foreach (var option in picker.Options)
            option.PropertyChanged += OnBlockerOptionChanged;
        return picker;
    }

    void OnBlockerOptionChanged(object? sender, PropertyChangedEventArgs e) {
        if (sender is not WorkItemPageBlockerOption option || e.PropertyName != nameof(WorkItemPageBlockerOption.IsSelected)) return;

        var otherBlockers = Blockers.Where(blocker => blocker.Id != option.Id);
        Blockers = new(option.IsSelected ? [.. otherBlockers, (option.Id, option.Title)] : [.. otherBlockers]);
    }

    string? DescribePullRequests() => _pullRequestCount switch {
        0 => null,
        1 => _mergedPullRequestCount == 1 ? "1 PR, merged" : "1 PR, none merged",
        _ => $"{_pullRequestCount} PRs, {(_mergedPullRequestCount == 0 ? "none" : _mergedPullRequestCount)} merged",
    };

    string? DescribeIssues() => _issueCount switch {
        0 => null,
        1 => "1 issue",
        _ => $"{_issueCount} issues",
    };

    static string JoinNonEmpty(params string?[] parts) => string.Join(" · ", parts.OfType<string>());
}
