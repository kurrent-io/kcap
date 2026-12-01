using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.Client.GroupChats;
using Capacitor.Models.Transcripts.ContextLog;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The group's open and unresolved turns as lines above the composer. A guest's introduction is never a line of its
/// own: while it runs the guest reads as joining, and a failed join reads as such. "Edit and resend" only drafts the
/// message back into the composer. A guest's failed main turn may be handed to a live or resumable host, once and only on
/// the user's word. A line the user acted on stays hidden until the group's detail changes.
public sealed class GroupTurnsViewModel : ReactiveObject, IDisposable {
    public const string CancelAction = "Cancel";
    public const string StopAction = "Stop";
    public const string ResendAction = "Edit and resend";

    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly Action<string> _draft;
    readonly CompositeDisposable _disposables = new();
    readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    /// Turns whose message the host took; their lines never come back.
    readonly HashSet<string> _handedOff = new(StringComparer.Ordinal);
    /// Turns being handed to the host right now.
    readonly HashSet<string> _handingOff = new(StringComparer.Ordinal);
    /// Why a switch to the host failed; the offer stays.
    readonly Dictionary<string, string> _switchFailures = new(StringComparer.Ordinal);
    /// Why the post after a switch failed; the host is main by then, so the offer is gone.
    readonly Dictionary<string, string> _postFailures = new(StringComparer.Ordinal);
    /// Turns whose agent was seen working; an idle agent only reads as finished after that, never from a stale prompt wait.
    readonly HashSet<Guid> _sawWorking = [];
    readonly GroupChatSeam? _seam;
    GroupChatState? _state;

    /// <param name="agentLabel">A vendor token's display name.</param>
    /// <param name="draft">Puts a message's text back into the composer.</param>
    /// <param name="seam">Tells whether a participant's agent is idle; without it a turn's line waits for the server to settle it.</param>
    public GroupTurnsViewModel(GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel, Action<string> draft,
            GroupChatSeam? seam = null) {
        _client = client;
        _seam = seam;
        _agentLabel = agentLabel;
        _draft = draft;
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => {
                if (Signature(state) != Signature(_state)) _dismissed.Clear();
                _state = state;
                Observe();
                Rebuild();
            })
            .DisposeWith(_disposables);
        seam?.RowChanges.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => {
                Observe();
                Rebuild();
            })
            .DisposeWith(_disposables);
    }

    /// What a line depends on; a re-read that brings the same turns and participants keeps a dismissal.
    static string Signature(GroupChatState? state) => state is null ? "" : string.Join('|',
        state.Detail.Turns.Select(t => $"{t.TurnId:N}:{t.State}:{t.Reason}")
            .Concat(state.Detail.Participants.Select(p => $"{p.ParticipantId}:{p.State}:{p.IsMain}")));

    public IReadOnlyList<GroupTurnRow> Rows {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    public bool HasRows => Rows.Count > 0;

    void Observe() {
        if (_seam is null || _state is not { } state) return;
        foreach (var turn in state.Detail.Turns.Where(t => t.State is GroupChatStates.Running or GroupChatStates.Waiting)) {
            if (state.Detail.Participants.FirstOrDefault(p => p.ParticipantId == turn.ParticipantId) is { } participant
                && _seam.IsIdle(participant) == false)
                _sawWorking.Add(turn.TurnId);
        }
    }

    /// The agent answered and is back at its prompt; the server settles the turn shortly, so the line is already done.
    bool Answered(GroupChatState state, GroupChatTurnDto turn) =>
        _seam is not null && _sawWorking.Contains(turn.TurnId)
        && state.Detail.Participants.FirstOrDefault(p => p.ParticipantId == turn.ParticipantId) is { } participant
        && _seam.IsIdle(participant) == true;

    void Rebuild() {
        var rows = new List<GroupTurnRow>();
        if (_state is { } state) {
            var detail = state.Detail;
            foreach (var participant in detail.Participants)
                if (!participant.IsHost && participant.State == GroupChatStates.Failed)
                    rows.Add(new($"join:{participant.ParticipantId}", GroupChatCopy.JoinFailed(_agentLabel(participant.Vendor)), null, false,
                        () => Task.CompletedTask));
            var anotherRunning = detail.Turns.Any(t => t.State == GroupChatStates.Running && t.Kind != GroupChatTurnKinds.Introduce);
            foreach (var turn in detail.Turns.OrderBy(t => t.RequestedAt)) {
                if (RowOf(state, turn, anotherRunning) is { } row && !_dismissed.Contains(row.Key) && !_handedOff.Contains(row.Key)) rows.Add(row);
            }
        }
        Rows = rows;
        this.RaisePropertyChanged(nameof(HasRows));
    }

    GroupTurnRow? RowOf(GroupChatState state, GroupChatTurnDto turn, bool anotherRunning) {
        var participant = state.Detail.Participants.FirstOrDefault(p => p.ParticipantId == turn.ParticipantId);
        var agent = _agentLabel(participant?.Vendor ?? "");
        var key = turn.TurnId.ToString("N");
        if (turn.Kind == GroupChatTurnKinds.Introduce)
            return GroupTimeline.IsOpen(turn.State) ? new($"joining:{key}", $"{agent} is joining", null, false, () => Task.CompletedTask) : null;

        GroupTurnRow Cancel(string text, string action = CancelAction, bool running = false) =>
            new(key, text, action, running, () => CancelAsync(state.Detail.GroupId, turn.TurnId, key), actionName: $"{action} {agent}'s turn");
        GroupTurnRow Resend(string text, bool hostMayContinue = true) {
            var host = hostMayContinue && !_handingOff.Contains(key) && !_postFailures.ContainsKey(key) ? HostToContinue(state, turn) : null;
            var continueWith = host is null ? null : $"Continue with {_agentLabel(host.Vendor)}";
            return new(key, _postFailures.GetValueOrDefault(key) ?? _switchFailures.GetValueOrDefault(key) ?? text, ResendAction, false, () => ResendAsync(state, turn.MessageId, key),
                continueWith, host is null ? null : () => ContinueWithHostAsync(state, turn.MessageId, host, key),
                actionName: $"Edit and resend your message to {agent}", fallbackName: continueWith is null ? null : $"{continueWith} in place of {agent}");
        }

        if (turn.State is GroupChatStates.Running || (turn.State == GroupChatStates.Waiting && !anotherRunning)) {
            if (Answered(state, turn)) return null;
        }

        return turn.State switch {
            GroupChatStates.Waiting => Cancel(anotherRunning ? $"Queued for {agent}" : $"Waiting for {agent}"),
            GroupChatStates.Running => Cancel($"{agent} is working", StopAction, running: true),
            GroupChatStates.Held => Cancel("Waiting for approval"),
            GroupChatStates.Unclear => Resend($"{agent} stopped without a clear finish"),
            GroupChatStates.Refused => Resend($"{agent} can't take messages right now", hostMayContinue: false),
            GroupChatStates.Failed => turn.Reason switch {
                GroupChatTurnFailureCodes.LaunchFailed => Resend($"{agent} couldn't start"),
                GroupChatTurnFailureCodes.NotDelivered => Resend($"Your message didn't reach {agent}"),
                GroupChatTurnFailureCodes.AgentStopped => Resend($"{agent} stopped before answering"),
                GroupChatTurnFailureCodes.SessionMoved => Resend($"{agent} moved to another session before answering", hostMayContinue: false),
                GroupChatTurnFailureCodes.TurnFailed => Resend(GroupChatCopy.TurnFailed(agent, FailureOf(state, turn.TurnId))),
                GroupChatTurnFailureCodes.HostNotResumable => Resend(GroupChatCopy.NotResumable(agent), hostMayContinue: false),
                GroupChatTurnFailureCodes.GroupClosed => new(key, $"The conversation closed before {agent} answered", null, false, () => Task.CompletedTask),
                _ => Resend($"{agent} didn't answer", hostMayContinue: false),
            },
            _ => null,
        };
    }

    /// The host, when a guest's main turn on a user's message failed and the host can take it: running, or stopped and
    /// resumable on the server's say when it is made main.
    static GroupChatParticipantDto? HostToContinue(GroupChatState state, GroupChatTurnDto turn) =>
        state.IsOpen && turn.Kind == GroupChatTurnKinds.Main && MessageOf(state, turn.MessageId) is { Text: not null, Author.Kind: LogAuthorKinds.User }
        && state.Detail.Participants.FirstOrDefault(p => p.IsHost) is { State: GroupChatStates.Live or GroupChatStates.Stopped } host
        && host.ParticipantId != turn.ParticipantId
            ? host
            : null;

    static GroupChatEntryDto? MessageOf(GroupChatState state, Guid messageId) =>
        state.Entries.LastOrDefault(e => e.MessageId == messageId && e.Kind == GroupChatEntryKinds.Message);

    static string? MessageText(GroupChatState state, Guid messageId) => MessageOf(state, messageId)?.Text;

    async Task ContinueWithHostAsync(GroupChatState state, Guid messageId, GroupChatParticipantDto host, string key) {
        if (_handingOff.Contains(key) || _handedOff.Contains(key) || MessageText(state, messageId) is not { } text) return;
        _handingOff.Add(key);
        _switchFailures.Remove(key);
        Rebuild();
        var groupId = state.Detail.GroupId;
        var label = _agentLabel(host.Vendor);
        var daemon = string.IsNullOrEmpty(state.Detail.DaemonName) ? GroupChatInput.UnreadDaemon : state.Detail.DaemonName;
        try {
            var made = await _client.MakeMainAsync(groupId, host.ParticipantId, CancellationToken.None);
            if (made.Kind != GroupChatCallKind.Ok && made.Code != GroupChatRefusalCodes.AlreadyMain) {
                _switchFailures[key] = GroupChatCopy.ContinueRefusal(made.Code, label, daemon);
                return;
            }
            var request = new PostGroupChatMessageRequestDto { MessageId = Guid.NewGuid(), Text = text };
            var posted = await _client.PostAsync(groupId, request, CancellationToken.None);
            if (posted.Kind == GroupChatCallKind.Unknown) posted = await _client.PostAsync(groupId, request, CancellationToken.None);
            if (posted.Kind == GroupChatCallKind.Ok) _handedOff.Add(key);
            else if (posted.Kind == GroupChatCallKind.Unknown)
                _postFailures[key] = $"Sent to {label}, delivery unconfirmed — check the chat before sending again";
            else _postFailures[key] = GroupChatCopy.Refusal(posted.Code, label, daemon) is { Length: > 0 } sentence ? sentence
                : GroupChatCopy.Refusal(null, label, daemon);
        } finally {
            _handingOff.Remove(key);
            Rebuild();
        }
    }

    static string? FailureOf(GroupChatState state, Guid turnId) =>
        state.Entries.LastOrDefault(e => e.Kind == GroupChatEntryKinds.TurnFailed && e.TurnId == turnId)?.Text;

    async Task CancelAsync(string groupId, Guid turnId, string key) {
        Dismiss(key);
        await _client.CancelTurnAsync(groupId, turnId, CancellationToken.None);
    }

    Task ResendAsync(GroupChatState state, Guid messageId, string key) {
        if (MessageText(state, messageId) is { } text) _draft(text);
        Dismiss(key);
        return Task.CompletedTask;
    }

    void Dismiss(string key) {
        _dismissed.Add(key);
        Rebuild();
    }

    public void Dispose() => _disposables.Dispose();
}
