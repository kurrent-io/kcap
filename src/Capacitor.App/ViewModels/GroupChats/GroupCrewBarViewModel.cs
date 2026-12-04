using System.Collections.ObjectModel;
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
/// guests in the order they joined, each with its status, its Stop while it runs a turn, and its menu. Every open turn
/// line's actions lead its agent's menu; the lines of an agent that left, or of a closed conversation, sit under ⋯.
/// Chips, menus and the idle chip are updated in place, so an open menu and keyboard focus survive a re-read and the clock.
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
    /// Turns already running when the bar first read the group count from when they were asked for; later ones from when
    /// the bar saw them start.
    HashSet<Guid>? _runningAtFirstRead;
    CrewIdleSummary? _idle;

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
                if (state is not null) _runningAtFirstRead ??= [.. state.Detail.Turns.Where(t => t.State == GroupChatStates.Running).Select(t => t.TurnId)];
                _state = state;
                Rebuild();
            })
            .DisposeWith(_disposables);
        participants.WhenAnyValue(p => p.Rows).Subscribe(_ => Rebuild()).DisposeWith(_disposables);
        turns.WhenAnyValue(t => t.Rows).Subscribe(_ => Rebuild()).DisposeWith(_disposables);
        ticks.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(_ => Tick()).DisposeWith(_disposables);
        if (invite is not null)
            invite.WhenAnyValue(i => i.IsOffered).Subscribe(_ => this.RaisePropertyChanged(nameof(CanInvite))).DisposeWith(_disposables);
    }

    public InviteChoicesViewModel? Invite { get; }

    /// The tick a running chip's clock advances on.
    public static IObservable<Unit> EverySecond() => Observable.Interval(TimeSpan.FromSeconds(1)).Select(_ => Unit.Default);

    public bool CanInvite => IsShown && _state is { IsOpen: true } && Invite?.IsOffered == true;

    /// While the session is an open group, and after a close while turn lines are left to act on.
    public bool IsShown { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// The main first, then the guests in join order; a guest that left is gone.
    public IReadOnlyList<CrewChip> Chips { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    /// <see cref="Chips"/> and, when any guest is idle, the chip they fold into once the bar runs out of room. Edited in place,
    /// so only an item that changes gets a new container.
    public ObservableCollection<object> Items { get; } = [];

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
        if (_state is not { } state) {
            Hide();
            return;
        }
        var name = GroupTimeline.Names(state.Entries, _agentLabel);
        var rowsOf = _turns.Rows.Where(r => r.ParticipantId is not null).GroupBy(r => r.ParticipantId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (!state.IsOpen) {
            _chips.Clear();
            _runningSince.Clear();
            SetChips([]);
            var leftover = Leftover(state.Detail.Participants, rowsOf, name);
            if (!CrewMenuItem.SameMenu(leftover, MoreMenu)) MoreMenu = leftover;
            IsShown = leftover.Count > 0;
            this.RaisePropertyChanged(nameof(CanInvite));
            return;
        }

        var present = state.Detail.Participants.Where(p => p.State != GroupChatStates.Left).ToList();
        var ordered = present.Where(p => p.IsMain).Concat(present.Where(p => !p.IsMain)).ToList();
        var rows = _turns.Rows.ToDictionary(r => r.Key, StringComparer.Ordinal);
        var seenRunning = new HashSet<Guid>();
        foreach (var participant in ordered) {
            if (!_chips.TryGetValue(participant.ParticipantId, out var chip)) _chips[participant.ParticipantId] = chip = new(participant.ParticipantId);
            Update(chip, state, participant, name(participant), rows, rowsOf.GetValueOrDefault(participant.ParticipantId) ?? [], seenRunning);
        }
        foreach (var gone in _chips.Keys.Except(ordered.Select(p => p.ParticipantId)).ToList()) _chips.Remove(gone);
        foreach (var stale in _runningSince.Keys.Except(seenRunning).ToList()) _runningSince.Remove(stale);

        SetChips([.. ordered.Select(p => _chips[p.ParticipantId])]);
        var more = More(state, Chips, Leftover(state.Detail.Participants.Where(p => p.State == GroupChatStates.Left), rowsOf, name));
        if (!CrewMenuItem.SameMenu(more, MoreMenu)) MoreMenu = more;
        IsShown = true;
        this.RaisePropertyChanged(nameof(CanInvite));
    }

    void Hide() {
        IsShown = false;
        _chips.Clear();
        SetChips([]);
        MoreMenu = [];
        this.RaisePropertyChanged(nameof(CanInvite));
    }

    /// Replaces the chip and item lists only when their members change; the idle chip is kept while the same guests idle.
    void SetChips(IReadOnlyList<CrewChip> chips) {
        if (!chips.SequenceEqual(Chips)) Chips = chips;
        var idle = chips.Where(c => c.IsIdleGuest).ToList();
        if (idle.Count == 0) _idle = null;
        else if (_idle is null || !_idle.Guests.SequenceEqual(idle)) _idle = new(idle);
        else _idle.Refresh();
        List<object> items = _idle is null ? [.. chips] : [.. chips, _idle];
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!items.Contains(Items[i])) Items.RemoveAt(i);
        for (var i = 0; i < items.Count; i++) {
            var at = Items.IndexOf(items[i]);
            if (at < 0) Items.Insert(i, items[i]);
            else if (at != i) Items.Move(at, i);
        }
    }

    /// Advances only the running chips' clocks.
    void Tick() {
        var now = _time.GetUtcNow();
        foreach (var chip in Chips)
            if (chip.Clock is var (since, isAsk)) {
                chip.StatusText = isAsk ? GroupChatCopy.CrewAnswering(now - since) : GroupChatCopy.CrewWorking(now - since);
                chip.RaiseDerived();
            }
    }

    /// The open turn lines of agents with no chip, each under its agent's name.
    static List<CrewMenuItem> Leftover(IEnumerable<GroupChatParticipantDto> participants, IReadOnlyDictionary<string, List<GroupTurnRow>> rowsOf,
            Func<GroupChatParticipantDto, string> name) {
        var items = new List<CrewMenuItem>();
        foreach (var participant in participants)
            if (rowsOf.TryGetValue(participant.ParticipantId, out var rows) && rows.Count > 0) {
                items.Add(CrewMenuItem.Caption(name(participant), participant.ParticipantId));
                items.AddRange(TurnItems(rows, captions: true));
            }
        return items;
    }

    /// Each line's own actions; with captions, the line's text above them.
    static IEnumerable<CrewMenuItem> TurnItems(IEnumerable<GroupTurnRow> rows, bool captions) {
        foreach (var row in rows) {
            if (captions) yield return new(row.Text, null, IsCaption: true, Key: row.Key);
            if (row.HasAction) yield return new(row.ActionLabel!, row.ActCommand, Key: row.Key);
            if (row.HasFallback) yield return new(row.FallbackLabel!, row.FallbackCommand, Key: row.Key);
        }
    }

    void Update(CrewChip chip, GroupChatState state, GroupChatParticipantDto participant, string label,
            IReadOnlyDictionary<string, GroupTurnRow> rows, List<GroupTurnRow> own, HashSet<Guid> seenRunning) {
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
        chip.Clock = lead is { State: GroupChatStates.Running, BlockedOn: null } running && _runningSince.TryGetValue(running.TurnId, out var since)
            ? (since, running.Kind == GroupChatTurnKinds.Ask)
            : null;
        chip.IsIdleGuest = !participant.IsMain && participant.State == GroupChatStates.Live && introduce is null && lead is null;
        // Any running line's Stop, even one behind a failure that leads the chip.
        chip.StopCommand = own.FirstOrDefault(r => r.ActionLabel == GroupTurnsViewModel.StopAction)?.ActCommand;
        chip.Detail = row?.Refusal ?? leadRow?.Text ?? (row is { HasStateText: true } ? row.StateText : null);
        chip.SetMenu(MenuOf(chip, participant, row, own));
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
                    _runningSince[turn.TurnId] = since = _runningAtFirstRead?.Contains(turn.TurnId) == true ? turn.RequestedAt : _time.GetUtcNow();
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

    IReadOnlyList<CrewMenuItem> MenuOf(CrewChip chip, GroupChatParticipantDto participant, GroupParticipantRow? row, List<GroupTurnRow> turns) {
        // One line reads as the chip's detail; several each lead with their text.
        var items = TurnItems(turns.OrderBy(t => t.Key.StartsWith("join:", StringComparison.Ordinal) ? 0 : 1), captions: turns.Count > 1).ToList();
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

    IReadOnlyList<CrewMenuItem> More(GroupChatState state, IReadOnlyList<CrewChip> chips, List<CrewMenuItem> leftover) {
        var candidates = _participants.Rows.Where(r => r.CanMakeMain).ToList();
        var items = new List<CrewMenuItem>(leftover);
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
        // The session the conversation stays with: the host's, or the main's once the host has left.
        var keeper = state.Detail.Participants.FirstOrDefault(p => p is { IsHost: true } && p.State != GroupChatStates.Left)
            ?? state.Detail.Participants.FirstOrDefault(p => p.IsMain);
        var name = keeper is null ? _agentLabel("") : GroupTimeline.Names(state.Entries, _agentLabel)(keeper);
        Pending = new("Close this conversation?",
            $"The guests stop and leave. {name} keeps running as a normal session.",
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
