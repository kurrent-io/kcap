using System.Reactive;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Client.GroupChats;
using Capacitor.App.ViewModels.Composer;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// Invite in the PARTICIPANTS section: brings another agent into an open group as a guest, from the harnesses of the
/// daemon the group is pinned to; on a host outside a group, the first invite creates the group. A guest answers read-only, which the server decides by its role, so nothing about its
/// posture is chosen here. The request id is fixed per attempt, so a retry of an unanswered invite repeats it.
/// Opened from an @ in the composer, it then asks the new guest the composer's text, under a message id fixed per ask.
public sealed class InviteChoicesViewModel : PinnedHarnessChoices {
    readonly GroupChatSession _group;
    readonly IGroupChatClient _client;
    readonly PlainSessionInvite? _plain;
    bool _plainOffered;
    string _hostDaemon = "";
    string? _hostVendor;
    GroupChatState? _state;
    IReadOnlyList<DaemonInfo> _daemons = [];
    string? _owner;
    DaemonInfo? _pinned;
    string[]? _offered;
    Guid _requestId = Guid.NewGuid();
    /// The harness the attempt's request id asks for; another choice is another guest.
    (string Vendor, string Model, string? Effort)? _choice;
    string? _failure;
    bool _busy;
    (Func<string> Text, Action<string> Sent)? _ask;
    Guid _askId = Guid.NewGuid();
    /// The guest this ask already brought in, so a retry after a failed ask does not invite again.
    (string GroupId, string ParticipantId)? _joined;
    bool _available;

    /// <param name="daemons">The server's daemon listing; the group's daemon is the one with its name and the host's owner.</param>
    /// <param name="owner">The host's owner; null matches the name alone.</param>
    /// <param name="plain">Null where Invite needs a group already.</param>
    public InviteChoicesViewModel(GroupChatSession group, IGroupChatClient client, IObservable<IReadOnlyList<DaemonInfo>> daemons,
            IObservable<string?> owner, IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>> modelCatalog,
            PlainSessionInvite? plain = null) : base(modelCatalog) {
        _group = group;
        _client = client;
        _plain = plain;
        if (plain is not null) {
            plain.Offered.ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(offered => { _plainOffered = offered; Refresh(); }).DisposeWith(Disposables);
            plain.DaemonName.ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(name => { _hostDaemon = name; Pin(); }).DisposeWith(Disposables);
            group.Row.ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(row => _hostVendor = row.Vendor).DisposeWith(Disposables);
        }
        group.State.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(state => { _state = state; Pin(); }).DisposeWith(Disposables);
        group.WhenAnyValue(g => g.IsAvailable)
            .Subscribe(available => { _available = available; Refresh(); }).DisposeWith(Disposables);
        daemons.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(listed => { _daemons = listed; Pin(); }).DisposeWith(Disposables);
        owner.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(id => { _owner = id; Pin(); }).DisposeWith(Disposables);

        InviteCommand = ReactiveCommand.CreateFromTask(InviteAsync, this.WhenAnyValue(vm => vm.CanInvite));
        Disposables.Add(InviteCommand);
        Revalidate();
    }

    /// The server offers group chat and the group is open, or the host is outside a group and could start one.
    public bool IsOffered {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Offered, the group's daemon is online, and no invite is in flight.
    public bool CanInvite {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Why Invite is disabled while offered.
    public string? DisabledReason {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasDisabledReason));
        }
    }

    public bool HasDisabledReason => DisabledReason is not null;

    /// Set when the chosen harness can only be asked to stay read-only on the group's daemon.
    public string? PostureNote {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasPostureNote));
        }
    }

    public bool HasPostureNote => PostureNote is not null;

    /// The last refused or failed invite's sentence.
    public string? Refusal {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasRefusal));
        }
    }

    public bool HasRefusal => Refusal is not null;

    public ReactiveCommand<Unit, Unit> InviteCommand { get; }

    public string ConfirmLabel {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "Invite";

    /// The offered harnesses not in the conversation; outside a group, every one but the host's.
    public IReadOnlyList<string> UninvitedVendors() {
        var present = Grouped
            ? _state!.Detail.Participants.Where(p => p.State is not (GroupChatStates.Left or GroupChatStates.Failed)).Select(p => p.Vendor).ToList()
            : _hostVendor is { } host ? [host] : [];
        return [.. Harnesses.Where(h => h.Available && !present.Contains(h.Vendor, StringComparer.OrdinalIgnoreCase)).Select(h => h.Vendor)];
    }

    /// Readies the panel to invite <paramref name="vendor"/> with its default model and effort, then ask it what
    /// <paramref name="text"/> holds at confirm; <paramref name="sent"/> is told the text it delivered.
    public void PrepareAsk(string vendor, Func<string> text, Action<string> sent) {
        if (_busy) return;
        _ = ChooseHarnessAsync(vendor);
        SelectedModel = "";
        SelectedEffort = null;
        _ask = (text, sent);
        _askId = Guid.NewGuid();
        _joined = null;
        ConfirmLabel = "Invite and ask";
    }

    /// The panel closed: an ask not yet confirmed is dropped, leaving its text where it was.
    public void Closed() {
        if (_busy) return;
        _ask = null;
        _joined = null;
        ConfirmLabel = "Invite";
    }

    /// Raised when the server accepted an invite: the panel closes.
    public event Action? Completed;

    /// An open clears the last refusal; the attempt's request id stays until it succeeds or the harness changes.
    public void Opened() {
        if (_busy) return;
        _failure = null;
        Refresh();
    }

    async Task InviteAsync() {
        if (!CanInvite) return;
        var vendor = SelectedVendor;
        var choice = (vendor, SelectedModel, SelectedEffort);
        if (_choice != choice) {
            _choice = choice;
            _requestId = Guid.NewGuid();
        }
        _busy = true;
        Refresh();
        try {
            if (_joined is null) {
                var invited = await JoinAsync(vendor);
                if (invited.Kind != GroupChatCallKind.Ok) {
                    _failure = GroupChatCopy.InviteRefusal(invited.Kind == GroupChatCallKind.Refused ? invited.Code : null, LabelOf(vendor), DaemonName);
                    return;
                }
                _requestId = Guid.NewGuid();
                _choice = null;
                if (_ask is not null && invited.Value is { ParticipantId: { } participant } value) _joined = (value.GroupId, participant);
            }
            if (_ask is { } ask && _joined is { } joined && !await AskAsync(ask, joined, LabelOf(vendor))) return;
            _failure = null;
            _ask = null;
            _joined = null;
            ConfirmLabel = "Invite";
            Completed?.Invoke();
        } finally {
            _busy = false;
            Refresh();
        }
    }

    /// The server holds an ask behind the guest's introduction, so it goes right after the invite is accepted. Text that
    /// names the guest alone asks nothing and stays in the composer.
    async Task<bool> AskAsync((Func<string> Text, Action<string> Sent) ask, (string GroupId, string ParticipantId) joined, string label) {
        var text = ask.Text();
        if (text.Replace("@" + label, "", StringComparison.Ordinal).Replace("@" + MentionHandles.Of(label), "", StringComparison.Ordinal).Trim().Length == 0)
            return true;
        var posted = await _client.PostAsync(joined.GroupId, new() {
            MessageId = _askId, Text = text, RecipientParticipantId = joined.ParticipantId,
        }, CancellationToken.None);
        if (posted.Kind == GroupChatCallKind.Ok) {
            ask.Sent(text);
            return true;
        }
        var sentence = posted.Kind == GroupChatCallKind.Refused ? GroupChatCopy.Refusal(posted.Code, label, DaemonName, label) : "";
        _failure = sentence.Length > 0 ? sentence : GroupChatCopy.Refusal(null, label, DaemonName);
        return false;
    }

    /// Invites into the open group, or creates one around the host; a create racing another app's invites into its group.
    async Task<GroupChatCall<GroupChatWriteResponseDto>> JoinAsync(string vendor) {
        var model = SelectedModel.Length > 0 ? SelectedModel : null;
        if (_group.GroupId is null && _plain is not null) {
            var created = await _client.CreateAsync(new() {
                RequestId = _requestId, HostAgentId = _plain.HostAgentId, Vendor = vendor, Model = model, Effort = SelectedEffort,
            }, CancellationToken.None);
            if (created is { Kind: GroupChatCallKind.Ok, Value: { } value }) _group.Adopt(value.GroupId);
            if (created.Code != GroupChatRefusalCodes.AlreadyGrouped || _group.GroupId is null) return created;
        }
        if (_group.GroupId is not { } groupId) return new(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.GroupClosed);
        return await _client.InviteAsync(groupId, new() {
            RequestId = _requestId, Vendor = vendor, Model = model, Effort = SelectedEffort,
        }, CancellationToken.None);
    }

    bool Grouped => _state is { IsOpen: true };

    void Pin() {
        var daemonName = DaemonName;
        _pinned = daemonName.Length == 0 ? null
            : _daemons.FirstOrDefault(d => d.Name == daemonName && (_owner is null || d.OwnerUserId == _owner));
        OfferModels(VendorModelMaps.FromRegistry(_pinned?.VendorModels));
        var vendors = _pinned?.SupportedVendors;
        if ((_offered is null) != (vendors is null) || (vendors is not null && !vendors.SequenceEqual(_offered!, StringComparer.Ordinal))) {
            _offered = vendors;
            Offer(vendors);
            return;
        }
        Refresh();
    }

    void Refresh() {
        IsOffered = _available && (Grouped || (_plain is not null && _plainOffered));
        DisabledReason = IsOffered && _pinned is not { Connected: true } ? GroupChatCopy.InviteOffline(DaemonName) : null;
        CanInvite = IsOffered && DisabledReason is null && !_busy;
        var enforced = _pinned?.HostedVendorCapabilities?.GetValueOrDefault(SelectedVendor)?.Contains(HostedVendorCapabilities.AskReadOnly) == true;
        PostureNote = enforced ? null : GroupChatCopy.PostureUnenforced(LabelOf(SelectedVendor));
        Refusal = _failure;
    }

    protected override string DaemonName => Grouped ? _state!.Detail.DaemonName : _plain is null ? _state?.Detail.DaemonName ?? "" : _hostDaemon;

    protected override string? PassedOverVendor => Grouped ? _state!.Main?.Vendor : _hostVendor;

    protected override void ChoicesChanged() => Refresh();
}
