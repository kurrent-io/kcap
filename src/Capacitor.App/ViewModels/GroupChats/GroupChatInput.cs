using System.Reactive.Disposables;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Client.GroupChats;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The workspace's own input while no group takes sends; the group's messages route while one does, read or not. A grouped send
/// carries a client-made message id, kept across a retry after an unknown outcome so the server records it once.
/// The server holds a message posted while a guest joins, so it reads as accepted and its turn shows it waiting.
public sealed class GroupChatInput : ChatInput {
    public const string AttachUnavailable = "Attachments aren't available in a conversation with more than one agent yet";
    public const string Unconfirmed = "delivery unconfirmed — check the chat before sending again";
    public const string NotPermitted = "You can't send to this conversation";
    /// Names the main in a refusal before the group's detail is read.
    public const string UnreadMain = "the main agent";
    /// Names the daemon in a refusal before the group's detail is read.
    public const string UnreadDaemon = "the agent's machine";

    readonly ChatInput _own;
    readonly GroupChatSession _group;
    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly CompositeDisposable _subscriptions = new();
    GroupChatState? _state;
    string? _groupId;
    bool _sending;
    string? _notice;
    /// The last send whose outcome is unknown; sending the same text again repeats its id.
    (string Text, Guid Id)? _unconfirmed;
    bool _disposed;

    public GroupChatInput(ChatInput own, GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel) {
        _own = own;
        _group = group;
        _client = client;
        _agentLabel = agentLabel;
        _subscriptions.Add(group.SendsTo.Subscribe(groupId => {
            if (groupId != _groupId) {
                // Only the notice saying why sends stopped going to the group outlives it.
                if (groupId is not null || _notice != NotPermitted) _notice = null;
                _unconfirmed = null;
            }
            _groupId = groupId;
            Raise();
        }));
        _subscriptions.Add(group.State.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(state => {
            _state = state;
            Raise();
        }));
        _subscriptions.Add(own.Changed.Subscribe(_ => { if (Routed is null || Read is null) Raise(); }));
    }

    /// The group sends go to; null routes everything to the own input.
    string? Routed => _disposed ? null : _groupId;

    /// The routed group's detail once read; until then hint and interrupt fall back to the own input.
    GroupChatState? Read => Routed is { } groupId && _state?.Detail.GroupId == groupId ? _state : null;

    public override SendAvailability Availability => Routed is null ? _own.Availability
        : Read is { IsOpen: false } ? SendAvailability.Ended
        : _sending ? SendAvailability.Sending
        : SendAvailability.Ready;

    public override bool CanAcceptText => Routed is null ? _own.CanAcceptText : Read is not { IsOpen: false } && !_sending;

    public override string Hint => Routed is null ? _notice ?? _own.Hint
        : _notice ?? (Availability switch {
            SendAvailability.Ended => GroupChatCopy.Refusal(GroupChatRefusalCodes.GroupClosed, "", Read!.Detail.DaemonName),
            SendAvailability.Sending => "Sending…",
            _ when Read is { } state => $"Enter sends to {MainLabel(state)} · Shift+Enter for a new line",
            _ => _own.Hint,
        });

    public override bool CanAttach => Routed is null && _own.CanAttach;
    public override string? AttachHint => Routed is null ? _own.AttachHint : AttachUnavailable;
    public override string? SenderUserId => _own.SenderUserId;
    public override ViewerIdentityDto? SenderIdentity => _own.SenderIdentity;
    public override bool CanInterrupt => Routed is null ? _own.CanInterrupt : Read is { } state && RunningTurn(state) is not null;
    public override string? ControlNote => Routed is null ? _own.ControlNote : null;
    public override bool CanDiscardQueued => Routed is null && _own.CanDiscardQueued;
    public override bool CanSendKeys => Routed is null && _own.CanSendKeys;
    public override bool CanResubmit => Routed is null && _own.CanResubmit;

    public override Task<bool> DiscardQueuedAsync(Guid dispatchId, CancellationToken ct) =>
        Routed is null ? _own.DiscardQueuedAsync(dispatchId, ct) : Task.FromResult(false);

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
        if (Routed is not { } groupId) {
            if (_notice is not null) {
                _notice = null;
                Raise();
            }
            return await _own.SendAsync(text, attachmentIds, ct);
        }
        if (!CanAcceptText || ct.IsCancellationRequested) return ChatSendOutcome.Rejected;
        if (attachmentIds.Count > 0) return Settle(ChatSendOutcome.Rejected, AttachUnavailable);
        var id = _unconfirmed is { } last && last.Text == text ? last.Id : Guid.NewGuid();
        var request = new PostGroupChatMessageRequestDto { MessageId = id, Text = text };
        _sending = true;
        _notice = null;
        Raise();
        GroupChatCall<GroupChatWriteResponseDto> call;
        try {
            call = await _client.PostAsync(groupId, request, ct);
            if (call.Kind == GroupChatCallKind.Unknown) call = await _client.PostAsync(groupId, request, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            _unconfirmed = (text, id);
            return Settle(ChatSendOutcome.Unconfirmed, Unconfirmed);
        }
        _unconfirmed = call.Kind == GroupChatCallKind.Unknown ? (text, id) : null;
        return call.Kind switch {
            GroupChatCallKind.Ok => Settle(ChatSendOutcome.Accepted, null),
            GroupChatCallKind.Refused => Settle(ChatSendOutcome.Rejected, RefusalOf(call.Code)),
            GroupChatCallKind.Unknown => Settle(ChatSendOutcome.Unconfirmed, Unconfirmed),
            GroupChatCallKind.NotFound => NotReadable(groupId),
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

    string MainLabel(GroupChatState state) => _agentLabel(state.Main.Vendor);

    string? RefusalOf(string? code) {
        var sentence = GroupChatCopy.Refusal(code, Read is { } state ? MainLabel(state) : UnreadMain, Read?.Detail.DaemonName is { Length: > 0 } daemon ? daemon : UnreadDaemon);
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

    public override void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _subscriptions.Dispose();
        _own.Dispose();
    }
}
