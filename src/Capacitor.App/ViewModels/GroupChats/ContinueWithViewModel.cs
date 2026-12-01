using System.Collections.Frozen;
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

/// "Continue with" on the composer: invites another agent into the host's group (creating the group first), makes it
/// main, then posts the composer's text to the group. The text never goes through the chat's own send: right after a
/// create the session has not read its group yet, so the chat's input would still be the host's, which the server
/// refuses once the host is no longer main. Request and message ids are fixed per attempt, so a retry repeats them.
public sealed class ContinueWithViewModel : ReactiveObject, ILaunchChoices, IDisposable {
    readonly string _hostAgentId;
    readonly GroupChatSession _group;
    readonly IGroupChatClient _client;
    readonly Func<string> _composerText;
    readonly Action _clearComposer;
    readonly CompositeDisposable _disposables = new();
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
    string? _failure;
    bool _busy;

    /// pinnedVendors: the host's daemon's advertised vendors (local daemon snapshot for a local host; the
    /// IRemoteAgentsService.Daemons entry with the row's MachineBadge and owner for a remote one); null = older daemon, all offered.
    /// pinnedCapabilities: that daemon's DaemonInfo.Capabilities; null from an older server, which leaves the check to its refusal.
    public ContinueWithViewModel(string hostAgentId, GroupChatSession group, IGroupChatClient client,
            IObservable<string[]?> pinnedVendors, IObservable<string[]?> pinnedCapabilities, IObservable<string> daemonName,
            IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>> modelCatalog,
            Func<string> composerText, Action clearComposer) {
        _hostAgentId = hostAgentId;
        _group = group;
        _client = client;
        _composerText = composerText;
        _clearComposer = clearComposer;
        Harnesses = HostedHarnessCatalog.Build(null);

        group.Row.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(row => { _row = row; Refresh(); }).DisposeWith(_disposables);
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => { _state = state; Refresh(); }).DisposeWith(_disposables);
        group.WhenAnyValue(g => g.IsAvailable)
            .Subscribe(_ => Refresh()).DisposeWith(_disposables);
        pinnedVendors.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(vendors => {
                Harnesses = HostedHarnessCatalog.Build(vendors);
                Revalidate();
            }).DisposeWith(_disposables);
        pinnedCapabilities.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(capabilities => { _capabilities = capabilities; Refresh(); }).DisposeWith(_disposables);
        daemonName.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(name => { _daemonName = name; Refresh(); }).DisposeWith(_disposables);
        modelCatalog.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(catalog => EffectiveModelCatalog = catalog).DisposeWith(_disposables);

        var canContinue = this.WhenAnyValue(vm => vm.CanContinue);
        ContinueCommand = ReactiveCommand.CreateFromTask(ContinueAsync, canContinue);
        SwitchToCommand = ReactiveCommand.CreateFromTask<ContinueWithParticipant>(SwitchToAsync,
            this.WhenAnyValue(vm => vm.IsOffered, vm => vm.IsBusy, (offered, busy) => offered && !busy));
        RetryAccountsCommand = ReactiveCommand.Create(() => { });
        _disposables.Add(ContinueCommand);
        _disposables.Add(SwitchToCommand);
        _disposables.Add(RetryAccountsCommand);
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
        ContinueLabel = _composerText().Trim().Length > 0 ? "Continue and send" : "Continue";
        Refresh();
    }

    async Task ContinueAsync() {
        if (!CanContinue) return;
        var vendor = SelectedVendor;
        var label = LabelOf(vendor);
        var choice = (vendor, SelectedModel, SelectedEffort);
        if (_choice != choice) {
            _choice = choice;
            _requestId = Guid.NewGuid();
            _joined = null;
        }
        IsBusy = true;
        try {
            if (_joined is not { } joined) {
                if (await JoinAsync(vendor, label) is not { } fresh) return;
                joined = fresh;
                _joined = joined;
            }
            if (!await MakeMainAsync(joined.GroupId, joined.ParticipantId, label)) return;
            await PostComposerAsync(joined.GroupId, label);
        } finally {
            IsBusy = false;
        }
    }

    async Task SwitchToAsync(ContinueWithParticipant participant) {
        if (_state?.Detail.GroupId is not { } groupId) return;
        IsBusy = true;
        try {
            _failure = null;
            if (!await MakeMainAsync(groupId, participant.ParticipantId, participant.Label)) return;
            await PostComposerAsync(groupId, participant.Label);
        } finally {
            IsBusy = false;
        }
    }

    async Task<(string GroupId, string ParticipantId)?> JoinAsync(string vendor, string label) {
        var model = SelectedModel.Length > 0 ? SelectedModel : null;
        if (_group.GroupId is not { } groupId) {
            var created = await _client.CreateAsync(new() {
                RequestId = _requestId, HostAgentId = _hostAgentId, Vendor = vendor, Model = model, Effort = SelectedEffort,
            }, CancellationToken.None);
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
        }, CancellationToken.None);
        if (invited is { Kind: GroupChatCallKind.Ok, Value.ParticipantId: { } invitedId }) return Done<(string, string)?>((groupId, invitedId));
        Fail(invited, label);
        return null;
    }

    async Task<bool> MakeMainAsync(string groupId, string participantId, string label) {
        var made = await _client.MakeMainAsync(groupId, participantId, CancellationToken.None);
        if (made.Kind == GroupChatCallKind.Ok || made.Code == GroupChatRefusalCodes.AlreadyMain) return Done(true);
        Fail(made, label);
        return false;
    }

    async Task PostComposerAsync(string groupId, string label) {
        var text = _composerText();
        if (text.Trim().Length == 0) {
            Finish();
            return;
        }
        if (_sentText != text) {
            _sentText = text;
            _sendId = Guid.NewGuid();
        }
        var posted = await _client.PostAsync(groupId, new() { MessageId = _sendId, Text = text }, CancellationToken.None);
        if (posted.Kind != GroupChatCallKind.Ok) {
            Fail(posted, label);
            return;
        }
        if (_composerText() == text) _clearComposer();
        Finish();
    }

    void Finish() {
        _requestId = Guid.NewGuid();
        _sendId = Guid.NewGuid();
        _joined = null;
        _choice = null;
        _sentText = null;
        _failure = null;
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
        this.RaisePropertyChanged(nameof(HasRefusal));
        this.RaisePropertyChanged(nameof(HasParticipants));
    }

    string LabelOf(string vendor) => HostedHarnessCatalog.LabelFor(Harnesses, vendor);

    /// The chosen harness stays while the daemon offers it; otherwise the first offered one besides the host's own.
    void Revalidate() {
        if (Harnesses.Any(h => h.Available && string.Equals(h.Vendor, SelectedVendor, StringComparison.OrdinalIgnoreCase))) {
            Refresh();
            return;
        }
        var hostVendor = _row?.Vendor;
        var next = Harnesses.FirstOrDefault(h => h.Available && !string.Equals(h.Vendor, hostVendor, StringComparison.OrdinalIgnoreCase))
            ?? Harnesses.FirstOrDefault(h => h.Available);
        SetVendor(next?.Vendor ?? HomeViewModel.DefaultVendor);
        Refresh();
    }

    void SetVendor(string vendor) {
        if (!string.Equals(vendor, SelectedVendor, StringComparison.OrdinalIgnoreCase)) SelectedModel = "";
        SelectedVendor = vendor;
    }

    public IReadOnlyList<HarnessOption> Harnesses {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string SelectedVendor {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string SelectedModel {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>> EffectiveModelCatalog {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty;

    public IReadOnlyList<ModelChoice> ModelChoicesFor(string vendor) =>
        EffectiveModelCatalog.TryGetValue(vendor, out var models) ? models : HostedHarnessCatalog.ModelChoicesFor(vendor);

    public Task ChooseHarnessAsync(string vendor) {
        SetVendor(vendor);
        Refresh();
        return Task.CompletedTask;
    }

    public string? UnavailableHarnessTip(HarnessOption harness) =>
        harness.Available ? null : HomeViewModel.HarnessUnavailableReason(harness.Label, _daemonName.Length > 0 ? _daemonName : null);

    public string? SelectedEffort {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The joining agent runs read-write in the host's worktree under the group's own policy, so these are not chosen here.
    public string SelectedPermissionMode {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = HomeViewModel.DefaultPermissionMode;

    public Task ChoosePermissionModeAsync(string mode) => Task.CompletedTask;

    public string SelectedCodexSandbox {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = HostedHarnessCatalog.DefaultCodexSandbox;

    public string SelectedCodexApproval {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = HostedHarnessCatalog.DefaultCodexApproval;

    /// No account, permission or posture choice.
    public bool AccountSection => false;
    public IReadOnlyList<AccountChoice> AccountRows => [];
    public string? SelectedAccountLabel => null;
    public string? AccountPendingText => null;
    public bool AccountRetryVisible => false;
    public IReadOnlyDictionary<string, AccountUsageView> AccountUsageById => FrozenDictionary<string, AccountUsageView>.Empty;
    public Task PickAccountAsync(string? accountId) => Task.CompletedTask;
    public ReactiveCommand<Unit, Unit> RetryAccountsCommand { get; }

    public void Dispose() => _disposables.Dispose();
}
