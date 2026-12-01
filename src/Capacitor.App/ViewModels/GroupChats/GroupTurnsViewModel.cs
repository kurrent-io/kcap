using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The group's open and unresolved turns as lines above the composer. A guest's introduction is never a line of its
/// own: while it runs the guest reads as joining, and a failed join reads as such. "Edit and resend" only drafts the
/// message back into the composer. A line the user acted on stays hidden until the group's detail changes.
public sealed class GroupTurnsViewModel : ReactiveObject, IDisposable {
    public const string CancelAction = "Cancel";
    public const string StopAction = "Stop";
    public const string ResendAction = "Edit and resend";

    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly Action<string> _draft;
    readonly CompositeDisposable _disposables = new();
    readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    GroupChatState? _state;

    /// <param name="agentLabel">A vendor token's display name.</param>
    /// <param name="draft">Puts a message's text back into the composer.</param>
    public GroupTurnsViewModel(GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel, Action<string> draft) {
        _client = client;
        _agentLabel = agentLabel;
        _draft = draft;
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => {
                if (Signature(state) != Signature(_state)) _dismissed.Clear();
                _state = state;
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
                if (RowOf(state, turn, anotherRunning) is { } row && !_dismissed.Contains(row.Key)) rows.Add(row);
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
            new(key, text, action, running, () => CancelAsync(state.Detail.GroupId, turn.TurnId, key));
        GroupTurnRow Resend(string text) => new(key, text, ResendAction, false, () => ResendAsync(state, turn.MessageId, key));

        return turn.State switch {
            GroupChatStates.Waiting => Cancel(anotherRunning ? $"Queued for {agent}" : $"Waiting for {agent}"),
            GroupChatStates.Running => Cancel($"{agent} is working", StopAction, running: true),
            GroupChatStates.Held => Cancel("Waiting for approval"),
            GroupChatStates.Unclear => Resend($"{agent} stopped without a clear finish"),
            GroupChatStates.Refused => Resend($"{agent} can't take messages right now"),
            GroupChatStates.Failed => turn.Reason switch {
                GroupChatTurnFailureCodes.LaunchFailed => Resend($"{agent} couldn't start"),
                GroupChatTurnFailureCodes.NotDelivered => Resend($"Your message didn't reach {agent}"),
                GroupChatTurnFailureCodes.AgentStopped => Resend($"{agent} stopped before answering"),
                GroupChatTurnFailureCodes.SessionMoved => Resend($"{agent} moved to another session before answering"),
                GroupChatTurnFailureCodes.TurnFailed => Resend(GroupChatCopy.TurnFailed(agent, FailureOf(state, turn.TurnId))),
                GroupChatTurnFailureCodes.GroupClosed => new(key, $"The conversation closed before {agent} answered", null, false, () => Task.CompletedTask),
                _ => Resend($"{agent} didn't answer"),
            },
            _ => null,
        };
    }

    static string? FailureOf(GroupChatState state, Guid turnId) =>
        state.Entries.LastOrDefault(e => e.Kind == GroupChatEntryKinds.TurnFailed && e.TurnId == turnId)?.Text;

    async Task CancelAsync(string groupId, Guid turnId, string key) {
        Dismiss(key);
        await _client.CancelTurnAsync(groupId, turnId, CancellationToken.None);
    }

    Task ResendAsync(GroupChatState state, Guid messageId, string key) {
        if (state.Entries.LastOrDefault(e => e.MessageId == messageId && e.Kind == GroupChatEntryKinds.Message) is { Text: { } text })
            _draft(text);
        Dismiss(key);
        return Task.CompletedTask;
    }

    void Dismiss(string key) {
        _dismissed.Add(key);
        Rebuild();
    }

    public void Dispose() => _disposables.Dispose();
}
