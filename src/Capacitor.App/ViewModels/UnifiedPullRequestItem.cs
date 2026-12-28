using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public sealed class UnifiedPullRequestItem : ReactiveObject {
    bool _canToggleReplies;

    internal UnifiedPullRequestItem(UnifiedPullRequestGroup group, PullRequestRow row) {
        Group = group;
        Row = row;
    }

    public UnifiedPullRequestGroup Group { get; }
    public PullRequestRow Row { get; }
    public UnifiedPullRequestGroup? Replies { get; private set; }
    public bool HasReplies => Replies is not null;
    public bool CanToggleReplies => _canToggleReplies;
    public bool RepliesExpanded {
        get => HasReplies;
        set { if (value != HasReplies && CanToggleReplies) Group.Page.ToggleReplies(Row.Id); }
    }
    public bool ShowsRepliesToggle => Row.IsThread && (HasReplies || Row.ReplyCount is null or > 0 || !Row.ReplyCountExact);
    public string RepliesLabel => HasReplies ? "Hide replies" : Row.ReplyCount switch {
        > 0 and var count when !Row.ReplyCountExact => $"Show {count}+ replies",
        1 => "Show 1 reply",
        > 1 and var count => $"Show {count} replies",
        _ => "Show replies",
    };
    public bool HasStatus => Row.Status is not null;
    public bool EmphasizeTitle => Row is { IsReviewer: false, IsCheck: false };
    public bool ShowDetail => Row.Detail.Length > 0 && !Row.IsReviewer;
    public string RepliesAccessibleName => $"{RepliesLabel} for {Row.Title}";

    internal void Update() {
        if (!Row.IsThread) return;
        var expanded = Group.Page.IsExpanded(Row.Id);
        this.RaiseAndSetIfChanged(ref _canToggleReplies, expanded || Group.Page.Context.UnifiedCanRead, nameof(CanToggleReplies));
        if (expanded && Replies is not null || !expanded && Replies is null) {
            Replies?.Update();
            return;
        }
        Replies = expanded ? new(Group.Page, "thread_comments", "Replies", Row.Id, Row.RootCommentId) : null;
        Replies?.Update();
        this.RaisePropertyChanged(nameof(Replies));
        this.RaisePropertyChanged(nameof(HasReplies));
        this.RaisePropertyChanged(nameof(ShowsRepliesToggle));
        this.RaisePropertyChanged(nameof(RepliesExpanded));
        this.RaisePropertyChanged(nameof(RepliesLabel));
        this.RaisePropertyChanged(nameof(RepliesAccessibleName));
    }
}
