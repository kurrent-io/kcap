using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.Client.GroupChats;
using Capacitor.Models.Transcripts.ContextLog;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The group's open and unresolved turns as lines above the composer, questions to guests among them. A guest's
/// introduction is never a line of its own: while it runs the guest reads as joining, and a failed join reads as such.
/// An unclear turn offers its latest output or a retry, a failed one a retry; "Edit and resend" only drafts the message
/// back into the composer, for a refused turn or one whose agent is no longer main. A guest's failed main turn may be
/// handed to a live or resumable host, once and only on the user's word. A line the user acted on stays hidden until the
/// group's detail changes; an action the server refused says why on its line.
public sealed class GroupTurnsViewModel : ReactiveObject, IDisposable {
    public const string CancelAction = "Cancel";
    public const string StopAction = "Stop";
    public const string ResendAction = "Edit and resend";
    public const string RetryAction = "Retry";
    public const string UseLatestAction = "Use latest output";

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
    /// Why a Retry or Use latest output did nothing; the line stays.
    readonly Dictionary<string, string> _actionFailures = new(StringComparer.Ordinal);
    /// Turns whose Retry or Use latest output is out.
    readonly HashSet<string> _acting = new(StringComparer.Ordinal);
    /// Turns whose agent was seen working; an idle agent only reads as finished after that, never from a stale prompt wait.
    readonly HashSet<Guid> _sawWorking = [];
    /// Turns whose agent went idle after working, to the count of states read by then. The server says nothing when an
    /// agent raises a prompt, so idle reads as answered only once a later read shows the turn unblocked.
    readonly Dictionary<Guid, int> _idleSince = [];
    int _reads;
    readonly GroupChatSession _group;
    readonly GroupChatSeam? _seam;
    GroupChatState? _state;

    /// <param name="agentLabel">A vendor token's display name.</param>
    /// <param name="draft">Puts a message's text back into the composer.</param>
    /// <param name="seam">Tells whether a participant's agent is idle; without it a turn's line waits for the server to settle it.</param>
    public GroupTurnsViewModel(GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel, Action<string> draft,
            GroupChatSeam? seam = null) {
        _client = client;
        _group = group;
        _seam = seam;
        _agentLabel = agentLabel;
        _draft = draft;
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => {
                if (Signature(state) != Signature(_state)) {
                    _dismissed.Clear();
                    _actionFailures.Clear();
                }
                _state = state;
                _reads++;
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
        var reread = false;
        foreach (var turn in state.Detail.Turns.Where(t => t.State is GroupChatStates.Running or GroupChatStates.Waiting)) {
            if (state.Detail.Participants.FirstOrDefault(p => p.ParticipantId == turn.ParticipantId) is not { } participant) continue;
            switch (_seam.IsIdle(participant)) {
                case false:
                    _sawWorking.Add(turn.TurnId);
                    _idleSince.Remove(turn.TurnId);
                    break;
                case true when _sawWorking.Contains(turn.TurnId) && _idleSince.TryAdd(turn.TurnId, _reads):
                    reread = true;
                    break;
            }
        }
        if (reread) _ = RereadAsync();
    }

    /// A reread that reads the same publishes nothing, so its completion counts as a read of the state already held. Counted
    /// on the UI scheduler, behind the state the reread published if it changed.
    async Task RereadAsync() {
        if (!await _group.RereadAsync().ConfigureAwait(false)) return;
        RxSchedulers.MainThreadScheduler.Schedule(() => {
            _reads++;
            Rebuild();
        });
    }

    /// The agent answered and is back at its prompt; the server settles the turn shortly, so the line is already done.
    bool Answered(GroupChatState state, GroupChatTurnDto turn) =>
        _seam is not null && turn.BlockedOn is null && _idleSince.TryGetValue(turn.TurnId, out var since) && _reads > since
        && state.Detail.Participants.FirstOrDefault(p => p.ParticipantId == turn.ParticipantId) is { } participant
        && _seam.IsIdle(participant) == true;

    void Rebuild() {
        var rows = new List<GroupTurnRow>();
        if (_state is { } state) {
            var detail = state.Detail;
            var name = GroupTimeline.Names(state.Entries, _agentLabel);
            foreach (var participant in detail.Participants)
                if (!participant.IsHost && participant.State == GroupChatStates.Failed)
                    rows.Add(new($"join:{participant.ParticipantId}", GroupChatCopy.JoinFailed(name(participant)), null, false,
                        () => Task.CompletedTask) { ParticipantId = participant.ParticipantId });
            // A guest's question runs beside the main's work, so it neither queues a turn nor waits behind one.
            var anotherRunning = detail.Turns.Any(t => t.State == GroupChatStates.Running && t.Kind is not (GroupChatTurnKinds.Introduce or GroupChatTurnKinds.Ask));
            var ordered = detail.Turns.OrderBy(t => t.RequestedAt).ToList();
            for (var i = 0; i < ordered.Count; i++) {
                var ahead = RunningAhead(detail, ordered, i, name);
                if (RowOf(state, ordered[i], anotherRunning, ahead, name) is { } row && !_dismissed.Contains(row.Key) && !_handedOff.Contains(row.Key)) {
                    row.ParticipantId = ordered[i].ParticipantId;
                    rows.Add(row);
                }
            }
        }
        Rows = rows;
        this.RaisePropertyChanged(nameof(HasRows));
    }

    /// The agent a queued turn waits behind, named only when every open turn ahead of it is that agent's running turn: the
    /// wire does not say which turn it queues behind, and a held or waiting turn ahead may be the one.
    static string? RunningAhead(GroupChatDetailDto detail, List<GroupChatTurnDto> ordered, int index, Func<GroupChatParticipantDto, string> name) {
        var open = ordered.Take(index).Where(t => t.Kind != GroupChatTurnKinds.Introduce && GroupTimeline.IsOpen(t.State)).ToList();
        if (open.Count == 0 || open.Any(t => t.State != GroupChatStates.Running)) return null;

        var runner = open[0].ParticipantId;
        if (open.Any(t => t.ParticipantId != runner)) return null;

        return detail.Participants.FirstOrDefault(p => p.ParticipantId == runner) is { } participant ? name(participant) : null;
    }

    GroupTurnRow? RowOf(GroupChatState state, GroupChatTurnDto turn, bool anotherRunning, string? ahead, Func<GroupChatParticipantDto, string> name) {
        var participant = state.Detail.Participants.FirstOrDefault(p => p.ParticipantId == turn.ParticipantId);
        var agent = participant is null ? _agentLabel("") : name(participant);
        var key = turn.TurnId.ToString("N");
        if (turn.Kind == GroupChatTurnKinds.Introduce)
            return GroupTimeline.IsOpen(turn.State)
                ? new($"joining:{key}", GroupChatCopy.Introducing(agent, turn.State == GroupChatStates.Running), null, false, () => Task.CompletedTask)
                : null;

        var isAsk = turn.Kind == GroupChatTurnKinds.Ask;
        var daemon = string.IsNullOrEmpty(state.Detail.DaemonName) ? GroupChatInput.UnreadDaemon : state.Detail.DaemonName;

        GroupTurnRow Cancel(string text, string action = CancelAction, bool running = false) =>
            new(key, text, action, running, () => CancelAsync(state.Detail.GroupId, turn.TurnId, key), actionName: $"{action} {agent}'s turn");
        GroupTurnRow Resend(string text) =>
            new(key, text, ResendAction, false, () => ResendAsync(state, turn.MessageId, key), actionName: $"Edit and resend your message to {agent}");
        GroupTurnRow Unclear(string text) =>
            new(key, _actionFailures.GetValueOrDefault(key) ?? text, UseLatestAction, false,
                () => ActAsync(key, ct => _client.AcceptOutputAsync(state.Detail.GroupId, turn.TurnId, ct), daemon),
                RetryAction, () => ActAsync(key, ct => _client.RetryAsync(state.Detail.GroupId, turn.TurnId, ct), daemon),
                actionName: $"Use {agent}'s latest output", fallbackName: $"Retry {agent}'s turn");
        GroupTurnRow Failed(string text, bool hostMayContinue = true) {
            // The server retries a main turn only on a participant that is still main; after a switch the message is drafted.
            if (!isAsk && participant is { IsMain: false }) return Resend(text);
            var host = hostMayContinue && !_handingOff.Contains(key) && !_postFailures.ContainsKey(key) ? HostToContinue(state, turn) : null;
            var continueWith = host is null ? null : $"Continue with {name(host)}";
            return new(key, _postFailures.GetValueOrDefault(key) ?? _switchFailures.GetValueOrDefault(key) ?? _actionFailures.GetValueOrDefault(key) ?? text,
                RetryAction, false, () => ActAsync(key, ct => _client.RetryAsync(state.Detail.GroupId, turn.TurnId, ct), daemon),
                continueWith, host is null ? null : () => ContinueWithHostAsync(state, turn.MessageId, host, name(host), key),
                actionName: $"Retry {agent}'s turn", fallbackName: continueWith is null ? null : $"{continueWith} in place of {agent}");
        }

        if (turn.State is GroupChatStates.Running || (turn.State == GroupChatStates.Waiting && (isAsk || !anotherRunning))) {
            if (Answered(state, turn)) return null;
        }

        if (turn is { State: GroupChatStates.Running, BlockedOn: { } blocker })
            return Cancel(GroupChatCopy.WaitingOnUser(agent, blocker), StopAction);

        if (isAsk)
            return turn.State switch {
                GroupChatStates.Waiting => Cancel(GroupChatCopy.WaitingBecause(agent, turn.Reason, ahead) ?? $"Waiting for {agent} to answer"),
                GroupChatStates.Running => Cancel($"{agent} is answering", StopAction, running: true),
                GroupChatStates.Held => Cancel("Waiting for approval"),
                GroupChatStates.Unclear => Unclear($"{agent} stopped without a clear answer"),
                GroupChatStates.Refused => Resend($"{agent} can't take questions right now"),
                GroupChatStates.Failed => turn.Reason switch {
                    GroupChatTurnFailureCodes.LaunchFailed => Failed(GroupChatCopy.LaunchFailed(agent, FailureOf(state, turn.TurnId))),
                    GroupChatTurnFailureCodes.NotDelivered => Failed($"Your question didn't reach {agent}"),
                    GroupChatTurnFailureCodes.AgentStopped => Failed($"{agent} stopped before answering"),
                    GroupChatTurnFailureCodes.SessionMoved => Failed($"{agent} moved to another session before answering"),
                    GroupChatTurnFailureCodes.TurnFailed => Failed(GroupChatCopy.AskFailed(agent, FailureOf(state, turn.TurnId))),
                    GroupChatTurnFailureCodes.HostNotResumable => Failed(GroupChatCopy.AskNotResumable(agent)),
                    GroupChatTurnFailureCodes.GroupClosed => new(key, $"The conversation closed before {agent} answered", null, false, () => Task.CompletedTask),
                    GroupChatTurnFailureCodes.RecipientBecameMain => new(key, GroupChatCopy.AskRecipientBecameMain(agent), null, false, () => Task.CompletedTask),
                    _ => Failed($"{agent} didn't answer"),
                },
                _ => null,
            };

        return turn.State switch {
            GroupChatStates.Waiting => Cancel(GroupChatCopy.WaitingBecause(agent, turn.Reason, ahead)
                ?? (anotherRunning ? $"Queued for {agent}" : $"Waiting for {agent}")),
            GroupChatStates.Running => Cancel($"{agent} is working", StopAction, running: true),
            GroupChatStates.Held => Cancel("Waiting for approval"),
            GroupChatStates.Unclear => Unclear($"{agent} stopped without a clear finish"),
            GroupChatStates.Refused => Resend($"{agent} can't take messages right now"),
            GroupChatStates.Failed => turn.Reason switch {
                GroupChatTurnFailureCodes.LaunchFailed => Failed(GroupChatCopy.LaunchFailed(agent, FailureOf(state, turn.TurnId))),
                GroupChatTurnFailureCodes.NotDelivered => Failed($"Your message didn't reach {agent}"),
                GroupChatTurnFailureCodes.AgentStopped => Failed($"{agent} stopped before answering"),
                GroupChatTurnFailureCodes.SessionMoved => Failed($"{agent} moved to another session before answering", hostMayContinue: false),
                GroupChatTurnFailureCodes.TurnFailed => Failed(GroupChatCopy.TurnFailed(agent, FailureOf(state, turn.TurnId))),
                GroupChatTurnFailureCodes.HostNotResumable => Failed(GroupChatCopy.NotResumable(agent), hostMayContinue: false),
                GroupChatTurnFailureCodes.GroupClosed => new(key, $"The conversation closed before {agent} answered", null, false, () => Task.CompletedTask),
                _ => Failed($"{agent} didn't answer", hostMayContinue: false),
            },
            _ => null,
        };
    }

    /// Sends a turn action once; success hides the line until the turn changes, a refusal says why on it.
    async Task ActAsync(string key, Func<CancellationToken, Task<GroupChatCall<GroupChatWriteResponseDto>>> act, string daemon) {
        if (!_acting.Add(key)) return;
        _actionFailures.Remove(key);
        try {
            var call = await act(CancellationToken.None);
            if (call.Kind == GroupChatCallKind.Ok) _dismissed.Add(key);
            else _actionFailures[key] = GroupChatCopy.TurnActionFailure(call.Kind, call.Code, daemon);
        } finally {
            _acting.Remove(key);
            Rebuild();
        }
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

    async Task ContinueWithHostAsync(GroupChatState state, Guid messageId, GroupChatParticipantDto host, string label, string key) {
        if (_handingOff.Contains(key) || _handedOff.Contains(key) || MessageText(state, messageId) is not { } text) return;
        _handingOff.Add(key);
        _switchFailures.Remove(key);
        Rebuild();
        var groupId = state.Detail.GroupId;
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
