using System.Reactive;
using System.Reactive.Linq;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// Wraps a workspace's own session info, feed opener, session ids and card agent ids. While no group is
/// known every wrapper passes its input through unchanged.
/// <param name="vendorCapabilities">The pinned daemon's capabilities per vendor, which say whose answers are read-only.</param>
public sealed class GroupChatSeam(GroupChatSession group, IAgentDirectory directory,
        IObservable<IReadOnlyDictionary<string, string[]>?>? vendorCapabilities = null) {
    public const string StartingStatus = "Starting";

    /// The feed key names the host's own key and the group, never the main, so a main change never switches the feed.
    /// While another participant is main, its row speaks for the session's status; before that row exists it is starting.
    public IObservable<ChatSessionInfo> Session(IObservable<ChatSessionInfo> own) =>
        own.CombineLatest(group.State, MainRowChanges(), (info, state, _) => Apply(info, state)).DistinctUntilChanged()
            .ObserveOn(RxSchedulers.MainThreadScheduler);

    /// Null when the workspace has no feed of its own, which keeps its chat unavailable.
    public Func<string, IChatTranscriptFeed>? Feeds(Func<string, IChatTranscriptFeed>? own, Func<string, IPagedTranscriptFeed> openSession,
            Func<string, string> agentLabel, TimeProvider time, Action<string> log) =>
        own is null ? null
        : key => GroupFeedKey.TryParse(key, out _, out _)
            ? new GroupTranscriptFeed(group, openSession, agentLabel, time, log, vendorCapabilities)
            : own(key);

    /// The main's session id while an open group is followed; the own one until the main has a session.
    public IObservable<string?> SessionIds(IObservable<string?> own) =>
        own.CombineLatest(group.State, (id, state) => state is { IsOpen: true } ? state.Main?.SessionId ?? id : id).DistinctUntilChanged();

    /// The main's agent id while an open group is followed.
    public IObservable<string> CardAgentIds(string ownAgentId) =>
        group.State.Select(state => state is { IsOpen: true } ? state.Main?.AgentId ?? ownAgentId : ownAgentId).DistinctUntilChanged();

    /// Whether the participant's agent sits at its prompt: true idle, false working, null unknown (no row, or no verdict yet).
    public bool? IsIdle(GroupChatParticipantDto participant) {
        if (RowOf(participant) is not { Status: "Running", AwaitingInput: { } waiting } row) return null;
        return waiting && !SessionStatusDots.IsWorking(row.Status, waiting, row.LiveSubagents);
    }

    /// Fires when any agent row changes.
    public IObservable<Unit> RowChanges => MainRowChanges();

    IObservable<Unit> MainRowChanges() => directory.Rows.Connect().Select(_ => Unit.Default).StartWith(Unit.Default);

    ChatSessionInfo Apply(ChatSessionInfo own, GroupChatState? state) {
        if (state is null || own.FeedKey is not { } ownKey) return own;
        var grouped = own with { FeedKey = GroupFeedKey.For(ownKey, state.Detail.GroupId) };
        if (state.Main is not { } main || main.IsHost || !state.IsOpen) return grouped;
        if (RowOf(main) is not { } row)
            return grouped with {
                Vendor = main.Vendor, Model = main.Model is { Length: > 0 } model ? model : null,
                Status = StartingStatus, StatusLabel = StartingStatus, AwaitingInput = null, Ended = false, TakesAttachments = false,
            };
        return grouped with {
            Vendor = row.Vendor, Model = row.Model, Status = row.Status, StatusLabel = SessionStatusDots.Label(row),
            AwaitingInput = row.AwaitingInput, Ended = SessionStatusDots.IsTerminal(row.Status), TakesAttachments = false,
        };
    }

    AgentRow? RowOf(GroupChatParticipantDto participant) {
        if (participant.AgentId is not { } id) return null;
        var local = directory.Rows.Lookup($"local:{id}");
        if (local.HasValue) return local.Value;
        var remote = directory.Rows.Lookup($"remote:{id}");
        return remote.HasValue ? remote.Value : null;
    }
}
