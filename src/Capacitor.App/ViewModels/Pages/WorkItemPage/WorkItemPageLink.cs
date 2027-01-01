using System.Collections.ObjectModel;
using Capacitor.Remote.Models;
using Lucide.Avalonia;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed record WorkItemPageLink(
    string ShortKey,
    string? Title,
    string? State,
    string? Url,
    string? PartTitle,
    bool IsPullRequest) {
    public bool IsMerged => string.Equals(State, "merged", StringComparison.OrdinalIgnoreCase);

    /// Nothing is left to do on it, so it sorts after what is still open.
    public bool IsSettled => State?.ToLowerInvariant() is "merged" or "closed" or "done" or "completed" or "canceled" or "cancelled";

    public LucideIconKind Icon => !IsPullRequest ? LucideIconKind.CircleDot
        : new PullRequestStatus(DisplayState, DisplayState.ToLowerInvariant()) switch {
            { IconKind: { } icon } => icon,
            { IsClosed: true } => LucideIconKind.CircleX,
            _ => LucideIconKind.GitPullRequest,
        };

    public string DisplayKey => ShortKey.StartsWith('!') ? $"PR#{ShortKey[1..]}" : ShortKey;

    public string DisplayTitle => Title is { Length: > 0 } title ? title : DisplayKey;

    public string DisplayState => State is { Length: > 0 } state ? char.ToUpperInvariant(state[0]) + state[1..].Replace('_', ' ') : "Open";

    public string Subtitle => $"{(IsPullRequest ? "Pull request" : "Issue")} · {DisplayState}";

    public string ToolTip => PartTitle is { } partTitle ? $"{DisplayKey} · {Subtitle} · {partTitle}" : $"{DisplayKey} · {Subtitle}";

    internal static ReadOnlyCollection<WorkItemPageLink> From(IEnumerable<WorkItemLinkDto> links, string? partTitle = null) =>
        new([.. links.Where(link => link.LinkClass != "reference")
            .Select(link => new WorkItemPageLink(link.ShortKey, link.Title, link.State, link.Url, partTitle, link.Kind == "pr"))]);
}
