using System.Globalization;
using Capacitor.Cli.Core.PullRequests;

namespace Capacitor.App.ViewModels;

public sealed record RailPullRequestMenuItem(PullRequestSubjectDto Subject, string? Title, string Lifecycle) {
    public string Label => string.IsNullOrWhiteSpace(Title) ? $"PR #{Subject.Number}" : Title;
    public string NumberLabel => "#" + Subject.Number.ToString(CultureInfo.InvariantCulture);
    public bool IsUnfinished => Lifecycle is "Open" or "Draft";
    public string Repository => $"{Subject.Owner}/{Subject.RepoName}";
    public PullRequestStatus Status => new(Lifecycle, Lifecycle.ToLowerInvariant());
    public KcapTip PickerTip => KcapTip.PullRequest(Subject.Number, Title, Status, Repository);
    public string Detail => $"{Subject.Owner}/{Subject.RepoName} #{Subject.Number} · {Lifecycle}";
}

public sealed record RailPullRequestSummary {
    public RailPullRequestSummary(IReadOnlyList<RailPullRequestMenuItem> menuItems) => MenuItems = [.. menuItems
        .OrderByDescending(item => item.IsUnfinished)
        .ThenByDescending(item => item.Subject.Number)
        .ThenBy(item => item.Subject.Owner, StringComparer.Ordinal)
        .ThenBy(item => item.Subject.RepoName, StringComparer.Ordinal)];

    /// Open and draft PRs first, then the highest number: the listing does not say when a PR was
    /// linked, so its number stands in for its age.
    public IReadOnlyList<RailPullRequestMenuItem> MenuItems { get; }
    RailPullRequestMenuItem? SingleItem => MenuItems.Count == 1 ? MenuItems[0] : null;
    public int Count => MenuItems.Count;
    public PullRequestSubjectDto? Subject => SingleItem?.Subject;
    public string Lifecycle => SingleItem?.Lifecycle ?? "Unknown";
    public PullRequestStatus Status => SingleItem?.Status ?? new("Unknown", "unknown");
}
