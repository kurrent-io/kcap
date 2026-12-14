using System.Reactive.Disposables;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.Composer;
using Capacitor.Client.GroupChats;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The workspace's own input while no group takes sends; the group's messages route while one does, read or not. A grouped send
/// carries a client-made message id, kept across a retry after an unknown outcome so the server records it once.
/// The server holds a message posted while a guest joins, so it reads as accepted and its turn shows it waiting.
/// A send goes to the main unless a guest was picked with @ or its text opens with one's name typed after @; only then does it
/// carry the message it is about. A typed @ naming a harness Invite offers opens the Invite panel instead of sending.
public sealed class GroupChatInput : ChatInput {
    public const string AttachUnavailable = "Attachments aren't available in a conversation with more than one agent yet";
    public const string Unconfirmed = "delivery unconfirmed — check the chat before sending again";
    public const string NotPermitted = "You can't send to this conversation";
    public const string SignedOut = "You're signed out of kcap. Sign in, then send again.";
    /// Names the main in a refusal before the group's detail is read.
    public const string UnreadMain = "the main agent";
    /// Names the daemon in a refusal before the group's detail is read.
    public const string UnreadDaemon = "the agent's machine";

    readonly ChatInput _own;
    readonly GroupChatSession _group;
    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly CompositeDisposable _subscriptions = new();
    IReadOnlyDictionary<string, string[]>? _vendorCapabilities;
    GroupChatState? _state;
    string? _groupId;
    bool _sending;
    string? _notice;
    /// The last send whose outcome is unknown; sending the same text to the same recipient again repeats its id.
    (string Text, string? Recipient, Guid? Pointed, Guid Id)? _unconfirmed;
    bool _pickDropped;
    bool _disposed;

    /// <param name="vendorCapabilities">The pinned daemon's per-vendor capabilities, which say whose asks run read-only.</param>
    /// <param name="invite">Where an @ can name an agent not in the conversation; null where nothing can be invited.</param>
    public GroupChatInput(ChatInput own, GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel,
            IObservable<IReadOnlyDictionary<string, string[]>?>? vendorCapabilities = null, InviteChoicesViewModel? invite = null) {
        _own = own;
        _group = group;
        _client = client;
        _agentLabel = agentLabel;
        Invite = invite;
        Participants = new ParticipantCompletion(Guests, Invitable, row => InviteRequested?.Invoke(row));
        if (vendorCapabilities is not null)
            _subscriptions.Add(vendorCapabilities.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(caps => _vendorCapabilities = caps));
        _subscriptions.Add(group.SendsTo.Subscribe(groupId => {
            var was = Routed;
            _groupId = groupId;
            Rerouted(was);
        }));
        _subscriptions.Add(group.State.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(state => {
            var was = Routed;
            _state = state;
            Rerouted(was);
        }));
        _subscriptions.Add(own.Changed.Subscribe(_ => { if (Routed is null || Read is null) Raise(); }));
    }

    void Rerouted(string? was) {
        if (Routed != was) {
            // Only the notice saying why sends stopped going to the group outlives it.
            if (Routed is not null || _notice != NotPermitted) _notice = null;
            _unconfirmed = null;
            Recipient = null;
            _pickDropped = false;
            Pointed = null;
            RaiseAsk();
        }
        Raise();
    }

    /// The group sends go to; null routes everything to the own input, as a closed group does: the host outlives it.
    string? Routed => _disposed || _groupId is not { } groupId || _state is { IsOpen: false } closed && closed.Detail.GroupId == groupId
        ? null : _groupId;

    /// The routed group's detail once read; until then hint and interrupt fall back to the own input.
    GroupChatState? Read => Routed is { } groupId && _state?.Detail.GroupId == groupId ? _state : null;

    public override SendAvailability Availability => Routed is null ? _own.Availability
        : _sending ? SendAvailability.Sending
        : SendAvailability.Ready;

    public override bool CanAcceptText => Routed is null ? _own.CanAcceptText : !_sending;

    public override string Hint => Routed is null ? _notice ?? _own.Hint
        : _notice ?? (Availability switch {
            SendAvailability.Sending => "Sending…",
            _ when Recipient is { } recipient => $"Enter asks {recipient.Display} · Shift+Enter for a new line",
            _ when Read is { } state => $"Enter sends to {MainLabel(state)} · Shift+Enter for a new line",
            _ => _own.Hint,
        });

    /// The participants an @ in the composer offers: everyone in the group but the main, a guest that left and one whose
    /// join failed.
    public ParticipantCompletion Participants { get; }

    /// Set by <see cref="Pick"/>; dropped once its token's text is edited or removed.
    public ComposerRecipient? Recipient { get; private set; }

    public PointedMessage? Pointed { get; private set; }

    public Guid? PointedMessageId => Pointed?.MessageId;

    /// While an edit has dropped the pick, it says where the message goes instead, until the composer empties.
    public string? RecipientLabel => Recipient is { } recipient ? $"Asking {recipient.Display}"
        : _pickDropped && Read is { } state ? $"Sends to {MainLabel(state)}" : null;

    public string? PointedLabel => Pointed is { } pointed ? $"Asking about {pointed.AuthorDisplay}: {pointed.Excerpt}" : null;

    /// Asks the composer to open the participant picker at its caret.
    public event Action? MentionRequested;

    public InviteChoicesViewModel? Invite { get; }

    /// An @ picked a harness not in the conversation: the composer opens the Invite panel for it.
    public event Action<InviteMention>? InviteRequested;

    public void Pick(ParticipantMention row, int start, int length) {
        Recipient = new(row.ParticipantId, row.Display, start, length);
        _pickDropped = false;
        RaiseAsk();
    }

    public void TrackEdit(string text) {
        if (Recipient is not { } recipient) {
            if (_pickDropped && text.Length == 0) {
                _pickDropped = false;
                RaiseAsk();
            }
            return;
        }
        var token = "@" + MentionHandles.Of(recipient.Display);
        if (recipient.Length == token.Length && recipient.Start >= 0 && recipient.Start + recipient.Length <= text.Length
            && string.CompareOrdinal(text, recipient.Start, token, 0, token.Length) == 0) return;
        Recipient = null;
        _pickDropped = text.Length > 0;
        RaiseAsk();
    }

    public void PointAt(PointedMessage message) {
        Pointed = message;
        RaiseAsk();
        MentionRequested?.Invoke();
    }

    public void ClearPointer() {
        if (Pointed is null) return;
        Pointed = null;
        RaiseAsk();
    }

    /// The group message a chat line at <paramref name="offset"/> is about: the latest one at or before it.
    /// Null before the group's first message, which covers the host's own history.
    public PointedMessage? PointerAt(long offset) {
        if (Read is not { } state) return null;
        var entry = state.Entries.LastOrDefault(e => e is { Kind: GroupChatEntryKinds.Message, MessageId: not null, Text: not null }
            && GroupFeedOffsets.IsAtOrAfter(offset, e.At));
        if (entry is null) return null;
        var author = entry.Author is { Display.Length: > 0 } named && named.Display != named.Id ? named.Display
            : entry.Author?.Vendor is { Length: > 0 } vendor ? _agentLabel(vendor) : entry.Author?.Display ?? "";
        return new(entry.MessageId!.Value, author, PointedMessage.ExcerptOf(entry.Text!));
    }

    public bool CanAskAbout(long offset) => Guests().Count > 0 && PointerAt(offset) is not null;

    IReadOnlyList<ParticipantMention> Guests() {
        if (Read is not { IsOpen: true } state) return [];
        var name = GroupTimeline.Names(state.Entries, _agentLabel);
        return [.. state.Detail.Participants
            .Where(p => !p.IsMain && p.State is not (GroupChatStates.Left or GroupChatStates.Failed))
            .Select(p => new ParticipantMention(p.ParticipantId, name(p), p.Vendor,
                _vendorCapabilities?.GetValueOrDefault(p.Vendor)?.Contains(HostedVendorCapabilities.AskReadOnly) == true, DetailOf(p)))];
    }

    /// Model and effort, each left out when unknown; the "default" effort says nothing.
    static string? DetailOf(GroupChatParticipantDto p) {
        string?[] parts = [p.Model, string.Equals(p.Effort, "default", StringComparison.OrdinalIgnoreCase) ? null : p.Effort];
        var shown = parts.Where(part => !string.IsNullOrWhiteSpace(part)).ToList();

        return shown.Count == 0 ? null : string.Join(" · ", shown);
    }

    /// Who a text opening with a typed "@handle" addresses: the whole token after the @, less trailing punctuation, matched
    /// exactly, ignoring case, against each name's handle and vendor id. The main is <see cref="TheMain"/>, a guest its
    /// <see cref="ParticipantMention"/>, an invitable harness its <see cref="InviteMention"/>; on a tie the main wins, then a
    /// guest. A token nobody has addresses nobody, never a shorter name it starts with.
    object? Addressed(string text) {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('@')) return null;
        var end = trimmed.IndexOfAny([' ', '\t', '\n', '\r']);
        var token = (end < 0 ? trimmed[1..] : trimmed[1..end]).TrimEnd(',', ':', ';', '.', '!', '?');
        List<(string Name, object Target)> names = [];
        if (Read is { IsOpen: true, Main: { } main } read) {
            names.Add((GroupTimeline.Names(read.Entries, _agentLabel)(main), TheMain));
            names.Add((_agentLabel(main.Vendor), TheMain));
            names.Add((main.Vendor, TheMain));
        }
        foreach (var guest in Guests()) {
            names.Add((guest.Display, guest));
            names.Add((guest.Vendor, guest));
        }
        foreach (var invite in Invitable()) {
            names.Add((invite.Display, invite));
            names.Add((invite.Vendor, invite));
        }
        return token.Length == 0 ? null
            : names.FirstOrDefault(n => string.Equals(MentionHandles.Of(n.Name), token, StringComparison.OrdinalIgnoreCase)).Target;
    }

    static readonly object TheMain = new();

    IReadOnlyList<InviteMention> Invitable() => Invite is { IsOffered: true } invite
        ? [.. invite.UninvitedVendors().Select(v => new InviteMention(v, _agentLabel(v)))]
        : [];

    public override bool CanAttach => Routed is null && _own.CanAttach;
    public override string? AttachHint => Routed is null ? _own.AttachHint : AttachUnavailable;
    public override string? SenderUserId => _own.SenderUserId;
    public override ViewerIdentityDto? SenderIdentity => _own.SenderIdentity;
    public override bool CanInterrupt => Routed is null ? _own.CanInterrupt : Read is { } state && RunningTurn(state) is not null;
    public override string? ControlNote => Routed is null ? _own.ControlNote : null;
    public override bool CanDiscardQueued => Routed is null && _own.CanDiscardQueued;
    public override bool CanSendKeys => Routed is null && _own.CanSendKeys;
    public override bool CanResubmit => Routed is null && _own.CanResubmit;

    public override Task<QueuedDiscard> DiscardQueuedAsync(Guid dispatchId, CancellationToken ct) =>
        Routed is null ? _own.DiscardQueuedAsync(dispatchId, ct) : Task.FromResult(QueuedDiscard.Kept);

    public override Task<bool> SendKeysAsync(byte[] keys, CancellationToken ct) =>
        Routed is null ? _own.SendKeysAsync(keys, ct) : Task.FromResult(false);

    public override Task<bool> ResubmitAsync(CancellationToken ct) => Routed is null ? _own.ResubmitAsync(ct) : Task.FromResult(false);

    public override void ConfirmLastSend() {
        if (Routed is null) {
            _own.ConfirmLastSend();
            return;
        }
        if (_sending || _notice != Unconfirmed) return;
        _notice = null;
        Raise();
    }

    public override async Task<ChatSendOutcome> SendAsync(string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) {
        var addressed = Recipient is null ? Addressed(text) : null;
        if (addressed is InviteMention invite) {
            InviteRequested?.Invoke(invite);
            return ChatSendOutcome.Rejected;
        }
        if (Routed is not { } groupId) {
            if (_notice is not null) {
                _notice = null;
                Raise();
            }
            return await _own.SendAsync(text, attachmentIds, ct);
        }
        if (!CanAcceptText || ct.IsCancellationRequested) return ChatSendOutcome.Rejected;
        if (attachmentIds.Count > 0) return Settle(ChatSendOutcome.Rejected, AttachUnavailable);
        if (GroupChatCopy.IsEmptyMessage(text)) return Settle(ChatSendOutcome.Rejected, GroupChatCopy.EmptyMessage);
        var typed = addressed as ParticipantMention;
        var recipient = Recipient?.ParticipantId ?? typed?.ParticipantId;
        var recipientDisplay = Recipient?.Display ?? typed?.Display;
        if (recipient is null) ClearPointer();
        var pointed = PointedMessageId;
        var id = _unconfirmed is { } last && (last.Text, last.Recipient, last.Pointed) == (text, recipient, pointed) ? last.Id : Guid.NewGuid();
        var request = new PostGroupChatMessageRequestDto { MessageId = id, Text = text, RecipientParticipantId = recipient, PointedMessageId = pointed };
        _sending = true;
        _notice = null;
        Raise();
        GroupChatCall<GroupChatWriteResponseDto> call;
        try {
            call = await _client.PostAsync(groupId, request, ct);
            if (call.Kind == GroupChatCallKind.Unknown) call = await _client.PostAsync(groupId, request, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            _unconfirmed = (text, recipient, pointed, id);
            return Settle(ChatSendOutcome.Unconfirmed, Unconfirmed);
        }
        _unconfirmed = call.Kind == GroupChatCallKind.Unknown ? (text, recipient, pointed, id) : null;
        if (call.Kind == GroupChatCallKind.Ok) {
            Recipient = null;
            _pickDropped = false;
            Pointed = null;
            RaiseAsk();
        }
        return call.Kind switch {
            GroupChatCallKind.Ok => Settle(ChatSendOutcome.Accepted, null),
            GroupChatCallKind.Refused => Settle(ChatSendOutcome.Rejected, RefusalOf(call.Code, recipientDisplay)),
            GroupChatCallKind.Unknown => Settle(ChatSendOutcome.Unconfirmed, Unconfirmed),
            GroupChatCallKind.NotFound => NotReadable(groupId),
            GroupChatCallKind.Unauthorized => Settle(ChatSendOutcome.Rejected, SignedOut),
            _ => Settle(ChatSendOutcome.Rejected, NotPermitted),
        };
    }

    public override async Task InterruptAsync(CancellationToken ct) {
        if (Routed is null) {
            await _own.InterruptAsync(ct);
            return;
        }
        if (Read is not { } state || RunningTurn(state) is not { } turn || ct.IsCancellationRequested) return;
        try {
            var call = await _client.CancelTurnAsync(state.Detail.GroupId, turn.TurnId, ct);
            if (call.Kind == GroupChatCallKind.Refused && GroupChatCopy.Refusal(call.Code, MainLabel(state), state.Detail.DaemonName) is { Length: > 0 } sentence) {
                _notice = sentence;
                Raise();
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        }
    }

    /// The introduction a guest runs as it joins is the server's own, so Stop never reaches it.
    static GroupChatTurnDto? RunningTurn(GroupChatState state) =>
        state.Detail.Turns.FirstOrDefault(t => t.State == GroupChatStates.Running && t.Kind != GroupChatTurnKinds.Introduce);

    string MainLabel(GroupChatState state) => state.Main is { } main ? GroupTimeline.Names(state.Entries, _agentLabel)(main) : UnreadMain;

    string? RefusalOf(string? code, string? recipient) {
        var sentence = GroupChatCopy.Refusal(code, Read is { } state ? MainLabel(state) : UnreadMain,
            Read?.Detail.DaemonName is { Length: > 0 } daemon ? daemon : UnreadDaemon, recipient);
        return sentence.Length == 0 ? null : char.ToUpperInvariant(sentence[0]) + sentence[1..];
    }

    /// A group the viewer may not see takes no further sends; the notice says why this one went nowhere.
    ChatSendOutcome NotReadable(string groupId) {
        _group.NotReadable(groupId);
        return Settle(ChatSendOutcome.Rejected, NotPermitted);
    }

    ChatSendOutcome Settle(ChatSendOutcome outcome, string? notice) {
        _sending = false;
        _notice = notice;
        Raise();
        return outcome;
    }

    void Raise() {
        if (_disposed) return;
        this.RaisePropertyChanged(nameof(Availability));
        this.RaisePropertyChanged(nameof(CanAcceptText));
        this.RaisePropertyChanged(nameof(CanInterrupt));
        this.RaisePropertyChanged(nameof(CanAttach));
        this.RaisePropertyChanged(nameof(AttachHint));
        this.RaisePropertyChanged(nameof(ControlNote));
        this.RaisePropertyChanged(nameof(CanDiscardQueued));
        this.RaisePropertyChanged(nameof(SenderIdentity));
        this.RaisePropertyChanged(nameof(SenderUserId));
        this.RaisePropertyChanged(nameof(Hint));
    }

    void RaiseAsk() {
        if (_disposed) return;
        this.RaisePropertyChanged(nameof(Recipient));
        this.RaisePropertyChanged(nameof(RecipientLabel));
        this.RaisePropertyChanged(nameof(Pointed));
        this.RaisePropertyChanged(nameof(PointedMessageId));
        this.RaisePropertyChanged(nameof(PointedLabel));
        this.RaisePropertyChanged(nameof(Hint));
    }

    public override void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _subscriptions.Dispose();
        _own.Dispose();
    }
}
