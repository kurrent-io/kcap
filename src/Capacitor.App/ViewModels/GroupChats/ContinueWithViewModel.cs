using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// "Continue with": invites another agent into the host's group (creating the group first), makes it main, then posts
/// the composer's text to the group. From a solo session the agent the session started with then leaves, which ends its
/// session: the new agent continues the work in its place. The text never goes through the chat's own send: right after
/// a create the session has not read its group yet, so the chat's input would still be the host's, which the server
/// refuses once the host is no longer main. Request and message ids are fixed per attempt, so a retry repeats them.
public sealed class ContinueWithViewModel : PinnedHarnessChoices {
    readonly string _hostAgentId;
    readonly GroupChatSession _group;
    readonly IGroupChatClient _client;
    readonly Func<string> _composerText;
    readonly Action _clearComposer;
    AgentRow? _row;
    GroupChatState? _state;
    string[]? _capabilities;
    string _daemonName = "";
    Guid _requestId = Guid.NewGuid();
    Guid _sendId = Guid.NewGuid();
    /// The participant this attempt already brought in, so a retry after a failed switch does not invite again.
    (string GroupId, string ParticipantId)? _joined;
    /// The harness the attempt's request id asks for; another choice is another guest.
    (string Vendor, string Model, string? Effort)? _choice;
    /// The text the attempt's message id carries; edited text is another message.
    string? _sentText;
    /// The attempt began on a solo session, so the host leaves once the new agent is main.
    bool _leavesHost;
    bool _madeMain;
    bool _posted;
    /// The new main's launch failed for good: finishing the switch cannot succeed.
    bool _mainFailed;
    string? _progress;
    readonly TimeProvider _time;
    readonly CancellationTokenSource _disposed = new();

    /// How long the host's leave waits between tries while the new main's agent is not running yet: about a minute in all,
    /// after which the host stays and the attempt can be retried.
    internal static readonly TimeSpan[] LeaveBackoff = [.. new[] { 1, 2, 4, 8, 8, 8, 8, 8, 8 }.Select(s => TimeSpan.FromSeconds(s))];
    string? _failure;
    bool _busy;

    /// pinnedVendors: the host's daemon's advertised vendors (local daemon snapshot for a local host; the
    /// IRemoteAgentsService.Daemons entry with the row's MachineBadge and owner for a remote one); null = older daemon, all offered.
    /// pinnedCapabilities: that daemon's DaemonInfo.Capabilities; null from an older server, which leaves the check to its refusal.
    public ContinueWithViewModel(string hostAgentId, GroupChatSession group, IGroupChatClient client,
            IObservable<string[]?> pinnedVendors, IObservable<string[]?> pinnedCapabilities, IObservable<string> daemonName,
            IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>> modelCatalog,
            Func<string> composerText, Action clearComposer, TimeProvider? time = null) : base(modelCatalog) {
        _time = time ?? TimeProvider.System;
        Disposables.Add(Disposable.Create(() => { _disposed.Cancel(); _disposed.Dispose(); }));
        _hostAgentId = hostAgentId;
        _group = group;
        _client = client;
        _composerText = composerText;
        _clearComposer = clearComposer;

        group.Row.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(row => { _row = row; Refresh(); }).DisposeWith(Disposables);
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => { _state = state; Refresh(); }).DisposeWith(Disposables);
        group.WhenAnyValue(g => g.IsAvailable)
            .Subscribe(_ => Refresh()).DisposeWith(Disposables);
        pinnedVendors.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(Offer).DisposeWith(Disposables);
        pinnedCapabilities.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(capabilities => { _capabilities = capabilities; Refresh(); }).DisposeWith(Disposables);
        daemonName.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(name => { _daemonName = name; Refresh(); }).DisposeWith(Disposables);

        var canContinue = this.WhenAnyValue(vm => vm.CanContinue);
        ContinueCommand = ReactiveCommand.CreateFromTask(ContinueAsync, canContinue);
        AskToContinueCommand = ReactiveCommand.CreateFromTask(AskToContinueAsync, canContinue);
        BackCommand = ReactiveCommand.Create(() => { IsConfirming = false; });
        FinishSwitchingCommand = ReactiveCommand.CreateFromTask(FinishSwitchingAsync, this.WhenAnyValue(vm => vm.CanFinishSwitching));
        KeepBothCommand = ReactiveCommand.Create(Finish, this.WhenAnyValue(vm => vm.IsHandOverFailed));
        Disposables.Add(AskToContinueCommand);
        Disposables.Add(BackCommand);
        Disposables.Add(FinishSwitchingCommand);
        Disposables.Add(KeepBothCommand);
        SwitchToCommand = ReactiveCommand.CreateFromTask<ContinueWithParticipant>(SwitchToAsync,
            this.WhenAnyValue(vm => vm.IsOffered, vm => vm.IsBusy, (offered, busy) => offered && !busy));
        Disposables.Add(ContinueCommand);
        Disposables.Add(SwitchToCommand);
        Revalidate();
    }

    /// The server offers group chat, the pinned daemon shares worktrees, and the host is hosted, owned and not ended. A
    /// closed group starts a new one.
    public bool IsOffered {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Every non-main participant of an open group that has not left.
    public IReadOnlyList<ContinueWithParticipant> Participants {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    public bool HasParticipants => Participants.Count > 0;

    public ReactiveCommand<ContinueWithParticipant, Unit> SwitchToCommand { get; }

    /// Invites the chosen harness, then makes it main.
    public ReactiveCommand<Unit, Unit> ContinueCommand { get; }

    /// The pick step's button: from a solo session it asks first, since the agent the session started with leaves;
    /// in a group it continues at once.
    public ReactiveCommand<Unit, Unit> AskToContinueCommand { get; }

    /// Back from the confirm step to the pick.
    public ReactiveCommand<Unit, Unit> BackCommand { get; }

    /// Showing the confirm step: the pick is made and the host's leave awaits the user's yes.
    public bool IsConfirming {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// What the confirm step says will happen.
    public string ConfirmText {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    /// A solo session's attempt once its group exists, until it finishes or the user keeps both agents: the chat shows
    /// it, since the card it started from is gone by then.
    public bool IsHandingOver {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The hand-over's current step while it runs, else why it stopped.
    public string? HandOverText {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The hand-over stopped short: the user finishes it or keeps both agents.
    public bool IsHandOverFailed {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// A stopped hand-over that a retry can still finish; not once the new main failed to start.
    public bool CanFinishSwitching {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Repeats only the steps the hand-over has not done, the host's leave last; it never invites again.
    public ReactiveCommand<Unit, Unit> FinishSwitchingCommand { get; }

    /// Ends the hand-over where it stopped: both agents stay in the conversation.
    public ReactiveCommand<Unit, Unit> KeepBothCommand { get; }

    /// Raised when an attempt finished: the panel closes, and the next open starts a fresh one.
    public event Action? Completed;

    /// "Continue", or "Continue and send" while the composer holds text.
    public string ContinueLabel {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "Continue";

    /// The last failed step's sentence, or the pre-check's.
    public string? Refusal {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool HasRefusal => Refusal is not null;

    /// Offered and not already continuing.
    public bool CanContinue {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsBusy {
        get => _busy;
        private set {
            this.RaiseAndSetIfChanged(ref _busy, value);
            Refresh();
        }
    }

    /// An open clears the last refusal and reads the label off the composer. The attempt's ids and the guest it brought
    /// in stay until it finishes, so a retry after reopening repeats them instead of inviting or posting twice, unless the
    /// harness or the text changed in between.
    public void Opened() {
        if (_busy) return;
        _failure = null;
        IsConfirming = false;
        ContinueLabel = _composerText().Trim().Length > 0 ? "Continue and send" : "Continue";
        Refresh();
    }

    async Task AskToContinueAsync() {
        if (_group.GroupId is not null) {
            await ContinueAsync();
            return;
        }
        ConfirmText = GroupChatCopy.ContinueConfirm(LabelOf(_row?.Vendor ?? ""), LabelOf(SelectedVendor));
        IsConfirming = true;
    }

    async Task ContinueAsync() {
        if (!CanContinue) return;
        IsConfirming = false;
        var vendor = SelectedVendor;
        var choice = (vendor, SelectedModel, SelectedEffort);
        // Once a solo session's group exists the attempt has its guest: another pick must not bring in a third agent.
        if (_choice != choice && !(_leavesHost && _joined is not null)) {
            _choice = choice;
            _requestId = Guid.NewGuid();
            _joined = null;
            _madeMain = _posted = false;
        }
        await RunAsync(join: true);
    }

    Task FinishSwitchingAsync() => _joined is null ? Task.CompletedTask : RunAsync(join: false);

    async Task RunAsync(bool join) {
        var label = LabelOf(_choice?.Vendor ?? SelectedVendor);
        var ct = _disposed.Token;
        IsBusy = true;
        try {
            if (_joined is not { } joined) {
                if (!join) return;
                _leavesHost = _group.GroupId is null;
                Step(GroupChatCopy.HandOverJoining(label));
                if (await JoinAsync(_choice!.Value.Vendor, label, ct) is not { } fresh) return;
                joined = fresh;
                _joined = joined;
            }
            if (!_madeMain) {
                Step(GroupChatCopy.HandOverMakingMain(label));
                if (!await MakeMainAsync(joined.GroupId, joined.ParticipantId, label, ct)) return;
                _madeMain = true;
            }
            if (!_posted) {
                Step(GroupChatCopy.HandOverSending(label));
                if (!await PostComposerAsync(joined.GroupId, label, ct)) return;
                _posted = true;
            }
            if (_leavesHost && !await HostLeavesAsync(joined.GroupId, label, ct)) return;
            Finish();
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } finally {
            _progress = null;
            if (!ct.IsCancellationRequested) IsBusy = false;
        }
    }

    void Step(string progress) {
        _progress = progress;
        Refresh();
    }

    async Task SwitchToAsync(ContinueWithParticipant participant) {
        if (_state?.Detail.GroupId is not { } groupId) return;
        IsBusy = true;
        try {
            _failure = null;
            if (!await MakeMainAsync(groupId, participant.ParticipantId, participant.Label, _disposed.Token)) return;
            if (await PostComposerAsync(groupId, participant.Label, _disposed.Token)) Finish();
        } catch (OperationCanceledException) when (_disposed.IsCancellationRequested) {
        } finally {
            IsBusy = false;
        }
    }

    async Task<(string GroupId, string ParticipantId)?> JoinAsync(string vendor, string label, CancellationToken ct) {
        var model = SelectedModel.Length > 0 ? SelectedModel : null;
        if (_group.GroupId is not { } groupId) {
            var created = await _client.CreateAsync(new() {
                RequestId = _requestId, HostAgentId = _hostAgentId, Vendor = vendor, Model = model, Effort = SelectedEffort,
            }, ct);
            if (created is { Kind: GroupChatCallKind.Ok, Value: { ParticipantId: { } participant } value }) {
                _group.Adopt(value.GroupId);
                return Done<(string, string)?>((value.GroupId, participant));
            }
            if (created.Code != GroupChatRefusalCodes.AlreadyGrouped || _group.GroupId is not { } listed) {
                Fail(created, label);
                return null;
            }
            groupId = listed;
        }
        var invited = await _client.InviteAsync(groupId, new() {
            RequestId = _requestId, Vendor = vendor, Model = model, Effort = SelectedEffort,
        }, ct);
        if (invited is { Kind: GroupChatCallKind.Ok, Value.ParticipantId: { } invitedId }) return Done<(string, string)?>((groupId, invitedId));
        Fail(invited, label);
        return null;
    }

    async Task<bool> MakeMainAsync(string groupId, string participantId, string label, CancellationToken ct) {
        var made = await _client.MakeMainAsync(groupId, participantId, ct);
        if (made.Kind == GroupChatCallKind.Ok || made.Code == GroupChatRefusalCodes.AlreadyMain) return Done(true);
        Fail(made, label);
        return false;
    }

    /// The host leaves once the new main's agent runs: the server refuses an earlier leave, and a main that never starts
    /// keeps the host so the user is not left without a running agent. A host already gone counts as done, so a retry
    /// repeats the leave safely.
    async Task<bool> HostLeavesAsync(string groupId, string mainLabel, CancellationToken ct) {
        var hostLabel = LabelOf(_row?.Vendor ?? "");
        foreach (var wait in LeaveBackoff.Prepend(TimeSpan.Zero)) {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct);
            var read = await _client.GetAsync(groupId, ct);
            if (read is not { Kind: GroupChatCallKind.Ok, Value: { } detail }) {
                Fail(read, mainLabel);
                return false;
            }
            if (detail.Participants.FirstOrDefault(p => p.IsHost) is not { } host || host.State == GroupChatStates.Left) return Done(true);
            var main = detail.Participants.FirstOrDefault(p => p.IsMain);
            if (main is { State: GroupChatStates.Failed }) {
                _mainFailed = true;
                _failure = GroupChatCopy.MainFailedToStart(mainLabel, hostLabel);
                Refresh();
                return false;
            }
            if (main is not { State: GroupChatStates.Live }) {
                Step(GroupChatCopy.HandOverWaiting(mainLabel));
                continue;
            }
            Step(GroupChatCopy.HandOverLeaving(hostLabel));
            var left = await _client.LeaveAsync(groupId, host.ParticipantId, ct);
            if (left.Kind == GroupChatCallKind.Ok || left.Code == GroupChatRefusalCodes.ParticipantLeft) return Done(true);
            if (left.Code == GroupChatRefusalCodes.MainNotReady) continue;
            Fail(left, LabelOf(host.Vendor));
            return false;
        }
        _failure = GroupChatCopy.MainNotRunningYet(mainLabel, hostLabel);
        Refresh();
        return false;
    }

    /// True once the text is out, or there was none to send.
    async Task<bool> PostComposerAsync(string groupId, string label, CancellationToken ct) {
        var text = _composerText();
        if (text.Trim().Length == 0) return true;
        if (_sentText != text) {
            _sentText = text;
            _sendId = Guid.NewGuid();
        }
        var posted = await _client.PostAsync(groupId, new() { MessageId = _sendId, Text = text }, ct);
        if (posted.Kind != GroupChatCallKind.Ok) {
            Fail(posted, label);
            return false;
        }
        if (_composerText() == text) _clearComposer();
        return true;
    }

    void Finish() {
        _requestId = Guid.NewGuid();
        _sendId = Guid.NewGuid();
        _joined = null;
        _choice = null;
        _sentText = null;
        _leavesHost = false;
        _madeMain = _posted = _mainFailed = false;
        _failure = null;
        IsConfirming = false;
        ContinueLabel = "Continue";
        Refresh();
        Completed?.Invoke();
    }

    T Done<T>(T value) {
        _failure = null;
        Refresh();
        return value;
    }

    void Fail<T>(GroupChatCall<T> call, string label) where T : class {
        var sentence = call.Kind == GroupChatCallKind.Refused ? GroupChatCopy.Refusal(call.Code, label, _daemonName) : "";
        _failure = sentence.Length > 0 ? sentence : GroupChatCopy.Refusal(null, label, _daemonName);
        Refresh();
    }

    void Refresh() {
        var row = _row;
        var hosted = row is { Origin: AgentOrigin.Local or AgentOrigin.Remote } && !row.IsAttached;
        var owned = row is { Origin: AgentOrigin.Local } or { OwnerIsViewer: true };
        var live = row is not null && !AgentRow.IsTerminalStatus(row.Status) && !row.IsEndedSession;
        var shared = _capabilities is null || _capabilities.Contains(DaemonCapabilities.SharedWorkspace, StringComparer.Ordinal);
        IsOffered = _group.IsAvailable && shared && hosted && owned && live;
        Participants = _state is { IsOpen: true } state
            ? [.. state.Detail.Participants
                .Where(p => !p.IsMain && p.State != GroupChatStates.Left)
                .Select(p => new ContinueWithParticipant(p.ParticipantId, p.Vendor, LabelOf(p.Vendor), p.Model is { Length: > 0 } m ? m : null))]
            : [];
        CanContinue = IsOffered && !_busy;
        Refusal = _failure;
        IsHandingOver = _leavesHost && _joined is not null;
        HandOverText = !IsHandingOver ? null : _busy && _progress is not null ? _progress : _failure;
        IsHandOverFailed = IsHandingOver && !_busy && _failure is not null;
        CanFinishSwitching = IsHandOverFailed && !_mainFailed;
        this.RaisePropertyChanged(nameof(HasRefusal));
        this.RaisePropertyChanged(nameof(HasParticipants));
    }

    protected override string DaemonName => _daemonName;

    protected override string? PassedOverVendor => _row?.Vendor;

    protected override void ChoicesChanged() => Refresh();
}
