using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// A host row "a1" (session "s-host") over a stubbed group client, a fake lane and a server offering group chat.
/// The client answers the current <see cref="Detail"/>; entries come from <see cref="Pages"/>, then an empty last page.
sealed class GroupChatRig : IDisposable {
    public static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public readonly FakeServerLane Lane = new();
    public readonly IGroupChatClient Client = Substitute.For<IGroupChatClient>();
    public readonly ILaunchClient Launch = Substitute.For<ILaunchClient>();
    public readonly FakeTimeProvider Time = new(T0);
    public readonly FakeAgentDirectory Directory = new();
    public readonly BehaviorSubject<AgentRow> Row;
    public readonly List<string> Logged = [];
    public readonly Queue<GroupChatEntryPageDto> Pages = new();
    public GroupChatDetailDto Detail = DetailWith("host");
    public GroupChatCallKind DetailKind = GroupChatCallKind.Ok;
    public bool Offered = true;
    readonly Lazy<GroupChatSession> _session;

    public GroupChatRig(string? listedGroup = "g1") {
        Launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(_ => Task.FromResult<IReadOnlySet<string>?>(
            Offered ? new HashSet<string> { GroupChatLaunchFeatures.GroupChat } : new HashSet<string>()));
        Client.GetAsync(default!, default).ReturnsForAnyArgs(_ => Task.FromResult(new GroupChatCall<GroupChatDetailDto>(DetailKind, DetailKind == GroupChatCallKind.Ok ? Detail : null)));
        Client.EntriesAsync(default!, default, default, default).ReturnsForAnyArgs(_ => Task.FromResult(
            new GroupChatCall<GroupChatEntryPageDto>(GroupChatCallKind.Ok, Pages.Count > 0 ? Pages.Dequeue() : new() { Entries = [] })));
        Client.CancelTurnAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        Client.LeaveAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        Row = new(HostRow(listedGroup));
        _session = new(() => new GroupChatSession(Row, Client, Lane, new GroupChatAvailability(Launch, Lane), Time, Logged.Add));
    }

    public GroupChatSession Session => _session.Value;

    public void Connect(int epoch = 1) => Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: epoch));

    public void Drop(int epoch = 1) => Lane.StatusSubject.OnNext(new(ServerLaneState.Retrying, Epoch: epoch));

    /// Connects and waits for the first state.
    public async Task<GroupChatState> ReadyAsync() {
        var first = Session.State.Where(s => s is not null).FirstAsync().ToTask();
        Connect();
        return (await first.WaitAsync(TimeSpan.FromSeconds(10)))!;
    }

    /// Pushes a nudge for the group and lets the debounce elapse.
    public void Nudge(string groupId = "g1") {
        Lane.GroupChatChangedSubject.OnNext(groupId);
        Time.Advance(GroupChatSession.NudgeWait);
    }

    public static async Task Until(Func<bool> condition) {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        if (!condition()) throw new TimeoutException("condition never held");
    }

    public static GroupChatCall<GroupChatWriteResponseDto> Written(string? participantId = null) =>
        new(GroupChatCallKind.Ok, new() { GroupId = "g1", ParticipantId = participantId });

    public static AgentRow HostRow(string? groupId) => new(
        Key: "remote:a1", Origin: AgentOrigin.Remote, Id: "a1", SessionId: "s-host", Kind: "agent", Vendor: "claude", Status: "Running",
        CreatedAt: DateTime.UnixEpoch, RepoPath: null, Title: null, Model: null, RequesterDisplay: null,
        WorktreePath: null, WorkLocation: null, BorrowedFrom: null, MachineBadge: "mac-mini",
        RepoGroupKey: "", RepoGroupLabel: "", CheckoutKey: "", CheckoutLabel: "", OwnerIsViewer: true) {
        GroupChat = groupId is null ? null : new() { GroupId = groupId, Role = GroupChatRoles.Host, IsMain = true },
    };

    public static AgentRow GuestRow(string agentId, string vendor, string status = "Running", AgentOrigin origin = AgentOrigin.Remote) =>
        HostRow(null) with {
            Key = $"{(origin == AgentOrigin.Local ? "local" : "remote")}:{agentId}", Origin = origin, Id = agentId,
            SessionId = $"s-{vendor}", Vendor = vendor, Status = status, Model = "gpt-5",
        };

    public static GroupChatDetailDto DetailWith(string main, string state = GroupChatStates.Open, params GroupChatTurnDto[] turns) => new() {
        GroupId = "g1", HostSessionId = "s-host", HostCutoffEventNumber = 2, State = state,
        MainParticipantId = main, DaemonName = "mac-mini", CreatedAt = T0, Turns = turns,
        Participants = [
            new() { ParticipantId = "host", Vendor = "claude", Model = "opus", IsHost = true, IsMain = main == "host", State = GroupChatStates.Live, AgentId = "a1", SessionId = "s-host" },
            new() { ParticipantId = "codex", Vendor = "codex", Model = "gpt-5", IsMain = main == "codex", State = GroupChatStates.Live, AgentId = "a2", SessionId = "s-codex" },
        ],
    };

    public static GroupChatTurnDto Turn(string state, string participant = "codex", string kind = GroupChatTurnKinds.Main,
            string? reason = null, Guid? id = null, Guid? messageId = null) => new() {
        TurnId = id ?? Guid.NewGuid(), ParticipantId = participant, Kind = kind, MessageId = messageId ?? Guid.NewGuid(),
        State = state, Reason = reason, RequestedAt = T0,
    };

    public void Dispose() {
        if (_session.IsValueCreated) _session.Value.Dispose();
        Directory.Dispose();
    }
}
