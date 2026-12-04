using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The work-context pane's PARTICIPANTS section: the group's agents, host first, then in the order they were invited.
/// Outside a group it lists the host alone, as main, where Invite can start a group.
public sealed class GroupParticipantsViewModel : ReactiveObject, IDisposable {
    public const string SharingNote = "Each agent's own session holds the conversation it was sent. Sharing one of them shares that text.";

    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly CompositeDisposable _disposables = new();
    readonly Dictionary<string, GroupParticipantRow> _rows = new(StringComparer.Ordinal);
    GroupChatState? _state;
    AgentRow? _host;
    GroupParticipantRow? _plainHost;

    /// <param name="agentLabel">A vendor token's display name.</param>
    /// <param name="invite">Null where this view cannot bring agents in.</param>
    public GroupParticipantsViewModel(GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel,
            InviteChoicesViewModel? invite = null) {
        _client = client;
        _agentLabel = agentLabel;
        Invite = invite;
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => {
                _state = state;
                Rebuild();
            })
            .DisposeWith(_disposables);
        group.Row.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(row => {
                _host = row;
                Rebuild();
            })
            .DisposeWith(_disposables);
        if (invite is not null)
            invite.WhenAnyValue(i => i.IsOffered)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(ShowsSection)))
                .DisposeWith(_disposables);
    }

    public InviteChoicesViewModel? Invite { get; }

    public bool IsGroup => _state is not null;

    /// In a group, or where Invite can start one.
    public bool ShowsSection => IsGroup || Invite?.IsOffered == true;

    public IReadOnlyList<GroupParticipantRow> Rows {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    /// (sessionId, title): an agent's own session, to show read-only in place of the chat.
    public event Action<string, string>? LinkedSessionOpened;

    public string? VendorOf(string sessionId) => _state?.VendorOf(sessionId);

    void Rebuild() {
        if (_state is not { } state) {
            _rows.Clear();
            Rows = Invite is not null && _host is { } host ? [PlainHost(host)] : [];
        } else {
            _plainHost = null;
            var ordered = state.Detail.Participants.OrderBy(p => p.IsHost ? 0 : 1).ToList();
            var hostMayLeave = ordered.FirstOrDefault(p => p.IsMain) is { IsHost: false, State: GroupChatStates.Live, SessionId: not null };
            foreach (var participant in ordered) {
                if (!_rows.TryGetValue(participant.ParticipantId, out var row))
                    _rows[participant.ParticipantId] = row = new GroupParticipantRow(participant.ParticipantId, MakeMainAsync, LeaveAsync,
                        (sessionId, title) => LinkedSessionOpened?.Invoke(sessionId, title));
                row.Update(participant, participant.Display is { Length: > 0 } display ? display : _agentLabel(participant.Vendor),
                    Joining(state, participant), state.IsOpen, hostMayLeave);
            }
            foreach (var gone in _rows.Keys.Except(ordered.Select(p => p.ParticipantId)).ToList()) _rows.Remove(gone);
            if (!Rows.Select(r => r.ParticipantId).SequenceEqual(ordered.Select(p => p.ParticipantId)))
                Rows = [.. ordered.Select(p => _rows[p.ParticipantId])];
        }
        this.RaisePropertyChanged(nameof(IsGroup));
        this.RaisePropertyChanged(nameof(ShowsSection));
    }

    GroupParticipantRow PlainHost(AgentRow host) {
        _plainHost ??= new GroupParticipantRow("host", _ => Task.CompletedTask, _ => Task.CompletedTask, (_, _) => { });
        _plainHost.Update(new() {
            ParticipantId = "host", Vendor = host.Vendor, Model = host.Model ?? "", IsHost = true, IsMain = true, State = GroupChatStates.Live,
        }, _agentLabel(host.Vendor), joining: false, groupOpen: false);
        return _plainHost;
    }

    static bool Joining(GroupChatState state, GroupChatParticipantDto participant) =>
        state.Detail.Turns.Any(t => t.ParticipantId == participant.ParticipantId && t.Kind == GroupChatTurnKinds.Introduce
            && GroupTimeline.IsOpen(t.State));

    async Task MakeMainAsync(GroupParticipantRow row) {
        if (_state?.Detail is not { } detail) return;
        var made = await _client.MakeMainAsync(detail.GroupId, row.ParticipantId, CancellationToken.None);
        if (made.Kind == GroupChatCallKind.Ok || made.Code == GroupChatRefusalCodes.AlreadyMain) {
            row.Refusal = null;
            return;
        }
        var sentence = made.Kind == GroupChatCallKind.Refused ? GroupChatCopy.Refusal(made.Code, row.AgentLabel, detail.DaemonName) : "";
        row.Refusal = sentence.Length > 0 ? sentence : GroupChatCopy.Refusal(null, row.AgentLabel, detail.DaemonName);
    }

    async Task LeaveAsync(GroupParticipantRow row) {
        if (_state?.Detail is not { } detail) return;
        var left = await _client.LeaveAsync(detail.GroupId, row.ParticipantId, CancellationToken.None);
        row.Refusal = left.Kind == GroupChatCallKind.Ok ? null
            : GroupChatCopy.LeaveRefusal(left.Kind == GroupChatCallKind.Refused ? left.Code : null, row.AgentLabel, detail.DaemonName);
    }

    public void Dispose() => _disposables.Dispose();
}
