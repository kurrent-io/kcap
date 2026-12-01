namespace Capacitor.App.ViewModels.GroupChats;

/// What a group's chat feed reads the group through.
public interface IGroupChatFeedSource {
    /// Replays the latest state on subscribe; null while there is no group to show.
    IObservable<GroupChatState?> State { get; }
    /// Completes once the entries after the last cursor are read.
    Task RefreshEntriesAsync(CancellationToken ct);
}
