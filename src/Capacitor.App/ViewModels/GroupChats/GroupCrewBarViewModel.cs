using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.ViewModels.Composer;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The crew bar above the composer while the session is an open group: one chip per participant, the main first and the
/// guests in the order they joined, each with its status, its Stop while it runs a turn, and its menu. It replaces the
/// side pane's participant list and the turn lines above the composer, so every action those offered is in a chip's
/// menu or the bar's own: a failed or waiting turn's actions lead its agent's menu.
public sealed class GroupCrewBarViewModel : ReactiveObject, IDisposable {
    public const string CloseLabel = "Close conversation";
    public const string ChangeMainCaption = "Change the main";

    readonly GroupParticipantsViewModel _participants;
    readonly GroupTurnsViewModel _turns;
    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly Action<string> _address;
    readonly TimeProvider _time;
    readonly CompositeDisposable _disposables = new();
    readonly Dictionary<string, CrewChip> _chips = new(StringComparer.Ordinal);
    /// When the bar first saw each turn running: the wire carries only when it was asked for.
    readonly Dictionary<Guid, DateTimeOffset> _runningSince = [];
    GroupChatState? _state;
    bool _read;

    /// <param name="address">Puts "@handle " at the start of the composer.</param>
    /// <param name="ticks">Advances the elapsed time on a running chip.</param>
    public GroupCrewBarViewModel(GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel,
            GroupParticipantsViewModel participants, GroupTurnsViewModel turns, InviteChoicesViewModel? invite,
            Action<string> address, TimeProvider time, IObservable<Unit> ticks) {
        _participants = participants;
        _turns = turns;
        _client = client;
        _agentLabel = agentLabel;
        _address = address;
        _time = time;
        Invite = invite;
        CloseCommand = ReactiveCommand.Create(AskToClose);
        CancelConfirmCommand = ReactiveCommand.Create(() => { Pending = null; });
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => {
                _state = state;
                Rebuild();
                _read = true;
            })
            .DisposeWith(_disposables);
        participants.WhenAnyValue(p => p.Rows).Subscribe(_ => Rebuild()).DisposeWith(_disposables);
        turns.WhenAnyValue(t => t.Rows).Subscribe(_ => Rebuild()).DisposeWith(_disposables);
        ticks.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(_ => { if (_runningSince.Count > 0) Rebuild(); }).DisposeWith(_disposables);
        if (invite is not null)
            invite.WhenAnyValue(i => i.IsOffered).Subscribe(_ => this.RaisePropertyChanged(nameof(CanInvite))).DisposeWith(_disposables);
    }

    public InviteChoicesViewModel? Invite { get; }

    /// The tick a running chip's clock advances on.
    public static IObservable<Unit> EverySecond() => Observable.Interval(TimeSpan.FromSeconds(1)).Select(_ => Unit.Default);

    public bool CanInvite => IsShown && Invite?.IsOffered == true;

    /// While the session is an open group.
    public bool IsShown { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// The main first, then the guests in join order; a guest that left is gone.
    public IReadOnlyList<CrewChip> Chips { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    /// <see cref="Chips"/> and, when any guest is idle, the chip they fold into once the bar runs out of room.
    public IReadOnlyList<object> Items { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    /// The ⋯ menu: change the main, close the conversation.
    public IReadOnlyList<CrewMenuItem> MoreMenu { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    /// A choice waiting for the owner's confirmation.
    public CrewConfirm? Pending {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasPending));
        }
    }

    public bool HasPending => Pending is not null;

    /// Why the last change the owner asked for did not go through.
    public string? Notice {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => Notice is not null;

    public string SharingNote => GroupParticipantsViewModel.SharingNote;

    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    public ReactiveCommand<Unit, Unit> CancelConfirmCommand { get; }

    void Rebuild() {
        if (_state is not { IsOpen: true } state) {
            IsShown = false;
            Chips = [];
            Items = [];
            MoreMenu = [];
            _chips.Clear();
            this.RaisePropertyChanged(nameof(CanInvite));
            return;
        }

        var name = GroupTimeline.Names(state.Entries, _agentLabel);
        var present = state.Detail.Participants.Where(p => p.State != GroupChatStates.Left).ToList();
        var ordered = present.Where(p => p.IsMain).Concat(present.Where(p => !p.IsMain)).ToList();
        var rows = _turns.Rows.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var seenRunning = new HashSet<Guid>();
        foreach (var participant in ordered) {
            if (!_chips.TryGetValue(participant.ParticipantId, out var chip)) _chips[participant.ParticipantId] = chip = new(participant.ParticipantId);
            Update(chip, state, participant, name(participant), rows, seenRunning);
        }
        foreach (var gone in _chips.Keys.Except(ordered.Select(p => p.ParticipantId)).ToList()) _chips.Remove(gone);
        foreach (var stale in _runningSince.Keys.Except(seenRunning).ToList()) _runningSince.Remove(stale);

        var chips = ordered.Select(p => _chips[p.ParticipantId]).ToList();
        if (!chips.SequenceEqual(Chips)) Chips = chips;
        var idle = chips.Where(c => c.IsIdleGuest).ToList();
        Items = idle.Count > 0 ? [.. chips, new CrewIdleSummary(idle)] : [.. chips];
        MoreMenu = More(state, chips);
        IsShown = true;
        this.RaisePropertyChanged(nameof(CanInvite));
    }

    void Update(CrewChip chip, GroupChatState state, GroupChatParticipantDto participant, string label,
            IReadOnlyDictionary<string, GroupTurnRow> rows, HashSet<Guid> seenRunning) {
        chip.Vendor = participant.Vendor;
        chip.Label = label;
        chip.IsMain = participant.IsMain;

        var row = _participants.Rows.FirstOrDefault(r => r.ParticipantId == participant.ParticipantId);
        var turns = state.Detail.Turns.Where(t => t.ParticipantId == participant.ParticipantId).OrderBy(t => t.RequestedAt).ToList();
        var introduce = turns.LastOrDefault(t => t.Kind == GroupChatTurnKinds.Introduce && GroupTimeline.IsOpen(t.State));
        // The turn the chip speaks for: the one the turn lines still show, the most pressing first.
        var lead = turns.Where(t => t.Kind != GroupChatTurnKinds.Introduce && rows.ContainsKey(t.TurnId.ToString("N")))
            .OrderBy(Urgency).ThenBy(t => t.RequestedAt).FirstOrDefault();
        var leadRow = lead is null ? null : rows[lead.TurnId.ToString("N")];

        (chip.StatusText, chip.Tone) = participant.State switch {
            GroupChatStates.Failed => (GroupChatCopy.CrewCouldntJoin, CrewTone.Failure),
            _ when introduce is not null => (introduce.State == GroupChatStates.Running ? GroupChatCopy.CrewIntroducing : GroupChatCopy.CrewStarting, CrewTone.Neutral),
            GroupChatStates.Invited or GroupChatStates.Launching => (GroupChatCopy.CrewStarting, CrewTone.Neutral),
            _ when lead is not null => StatusOf(state, lead, seenRunning),
            GroupChatStates.Stopped => (GroupChatCopy.CrewOffline, CrewTone.Neutral),
            _ => (GroupChatCopy.CrewIdle, CrewTone.Neutral),
        };
        chip.IsIdleGuest = !participant.IsMain && participant.State == GroupChatStates.Live && introduce is null && lead is null;
        chip.StopCommand = lead is { State: GroupChatStates.Running } && leadRow is { ActionLabel: GroupTurnsViewModel.StopAction }
            ? leadRow.ActCommand
            : null;
        chip.Detail = row?.Refusal ?? leadRow?.Text ?? (row is { HasStateText: true } ? row.StateText : null);
        chip.Menu = MenuOf(chip, participant, row, leadRow);
        chip.RaiseDerived();
    }

    static int Urgency(GroupChatTurnDto turn) => turn.State switch {
        GroupChatStates.Running when turn.BlockedOn is not null => 0,
        GroupChatStates.Held => 0,
        GroupChatStates.Failed or GroupChatStates.Unclear or GroupChatStates.Refused => 1,
        GroupChatStates.Running => 2,
        _ => 3,
    };

    (string, CrewTone) StatusOf(GroupChatState state, GroupChatTurnDto turn, HashSet<Guid> seenRunning) {
        var isAsk = turn.Kind == GroupChatTurnKinds.Ask;
        switch (turn.State) {
            case GroupChatStates.Running when turn.BlockedOn is { } blocker:
                return (blocker == GroupChatTurnBlockers.Question ? GroupChatCopy.CrewNeedsAnswer : GroupChatCopy.CrewNeedsApproval, CrewTone.Attention);
            case GroupChatStates.Held:
                return (GroupChatCopy.CrewNeedsApproval, CrewTone.Attention);
            case GroupChatStates.Running: {
                seenRunning.Add(turn.TurnId);
                if (!_runningSince.TryGetValue(turn.TurnId, out var since))
                    _runningSince[turn.TurnId] = since = _read ? _time.GetUtcNow() : turn.RequestedAt;
                var elapsed = _time.GetUtcNow() - since;
                return (isAsk ? GroupChatCopy.CrewAnswering(elapsed) : GroupChatCopy.CrewWorking(elapsed), CrewTone.Active);
            }
            case GroupChatStates.Waiting:
                return (GroupChatCopy.CrewQueued(QueuePosition(state, turn)), CrewTone.Neutral);
            case GroupChatStates.Failed or GroupChatStates.Unclear or GroupChatStates.Refused:
                return (isAsk ? GroupChatCopy.CrewCouldntAnswer : GroupChatCopy.CrewCouldntFinish, CrewTone.Failure);
            default:
                return (GroupChatCopy.CrewIdle, CrewTone.Neutral);
        }
    }

    /// A question waits behind that guest's own earlier questions; a main turn behind every earlier main turn still open.
    static int QueuePosition(GroupChatState state, GroupChatTurnDto turn) =>
        1 + state.Detail.Turns.Count(t => t.TurnId != turn.TurnId && t.RequestedAt <= turn.RequestedAt && GroupTimeline.IsOpen(t.State)
            && t.Kind == turn.Kind && t.Kind != GroupChatTurnKinds.Introduce
            && (turn.Kind != GroupChatTurnKinds.Ask || t.ParticipantId == turn.ParticipantId)
            && t.State == GroupChatStates.Waiting);

    IReadOnlyList<CrewMenuItem> MenuOf(CrewChip chip, GroupChatParticipantDto participant, GroupParticipantRow? row, GroupTurnRow? turn) {
        var items = new List<CrewMenuItem>();
        if (turn is not null) {
            if (turn.HasAction) items.Add(new(turn.ActionLabel!, turn.ActCommand));
            if (turn.HasFallback) items.Add(new(turn.FallbackLabel!, turn.FallbackCommand));
        }
        if (!participant.IsMain && participant.State == GroupChatStates.Live)
            items.Add(new($"Ask {chip.Label}…", ReactiveCommand.Create(() => _address(MentionHandles.Of(chip.Label)))));
        if (row is not null) {
            foreach (var session in row.Sessions)
                items.Add(new(session.Label == GroupParticipantRow.CurrentSession ? "Open its session" : session.Label,
                    ReactiveCommand.Create(() => { row.OpenSessionCommand.Execute(session.SessionId).Subscribe(); })));
            if (row.CanMakeMain) items.Add(new($"Make {chip.Label} the main…", ReactiveCommand.Create(() => AskToMakeMain(row, chip.Label))));
            if (row.CanLeave)
                items.Add(new("Remove from conversation", ReactiveCommand.Create(() => Run(row.LeaveCommand, row)), IsDanger: true));
        }
        return items;
    }

    IReadOnlyList<CrewMenuItem> More(GroupChatState state, IReadOnlyList<CrewChip> chips) {
        var candidates = _participants.Rows.Where(r => r.CanMakeMain).ToList();
        var items = new List<CrewMenuItem>();
        if (candidates.Count > 0) {
            items.Add(CrewMenuItem.Caption(ChangeMainCaption));
            foreach (var row in candidates) {
                var label = chips.FirstOrDefault(c => c.ParticipantId == row.ParticipantId)?.Label ?? row.AgentLabel;
                items.Add(new($"Make {label} the main…", ReactiveCommand.Create(() => AskToMakeMain(row, label))));
            }
        }
        if (state.IsOpen) items.Add(new(CloseLabel, CloseCommand, IsDanger: true));
        return items;
    }

    void AskToMakeMain(GroupParticipantRow row, string label) {
        var main = Chips.FirstOrDefault(c => c.IsMain)?.Label ?? "The main agent";
        Pending = new($"Make {label} the main?",
            $"{label} takes over the work in this chat and worktree. {main} stays as a read-only guest.",
            "Make main", ReactiveCommand.Create(() => {
                Pending = null;
                Run(row.MakeMainCommand, row);
            }));
    }

    void AskToClose() {
        if (_state is not { IsOpen: true } state) return;
        var host = state.Detail.Participants.FirstOrDefault(p => p.IsHost) is { } h
            ? GroupTimeline.Names(state.Entries, _agentLabel)(h)
            : _agentLabel("");
        Pending = new("Close this conversation?",
            $"The guests stop and leave. {host} keeps running as a normal session.",
            "Close", ReactiveCommand.CreateFromTask(CloseAsync), IsDanger: true);
    }

    async Task CloseAsync() {
        Pending = null;
        if (_state?.Detail is not { } detail) return;
        var closed = await _client.CloseAsync(detail.GroupId, CancellationToken.None);
        Notice = closed.Kind == GroupChatCallKind.Ok || closed.Code == GroupChatRefusalCodes.GroupClosed ? null
            : closed.Kind == GroupChatCallKind.Refused ? GroupChatCopy.Refusal(closed.Code, "", detail.DaemonName) is { Length: > 0 } sentence
                ? sentence
                : GroupChatCopy.CloseFailed
            : GroupChatCopy.CloseFailed;
    }

    /// Runs a participant command, then carries its refusal, if any, to the bar.
    void Run(ReactiveCommand<Unit, Unit> command, GroupParticipantRow row) {
        Notice = null;
        command.Execute().Subscribe(_ => { }, _ => { }, () => {
            Notice = row.Refusal;
            Rebuild();
        });
    }

    public void Dispose() => _disposables.Dispose();
}
