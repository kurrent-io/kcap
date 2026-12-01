using System.Reactive.Disposables;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Client.GroupChats;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The workspace's own input while no group is known; the group's messages route while one is. A grouped send
/// carries a client-made message id, kept across a retry after an unknown outcome so the server records it once.
/// The server holds a message posted while a guest joins, so it reads as accepted and its turn shows it waiting.
public sealed class GroupChatInput : ChatInput {
    public const string AttachUnavailable = "Attachments aren't available in a conversation with more than one agent yet";
    public const string Unconfirmed = "delivery unconfirmed — check the chat before sending again";
    public const string NotPermitted = "You can't send to this conversation";

    readonly ChatInput _own;
    readonly IGroupChatClient _client;
    readonly Func<string, string> _agentLabel;
    readonly CompositeDisposable _subscriptions = new();
    GroupChatState? _state;
    bool _sending;
    string? _notice;
    /// The last send whose outcome is unknown; sending the same text again repeats its id.
    (string Text, Guid Id)? _unconfirmed;
    bool _disposed;

    public GroupChatInput(ChatInput own, GroupChatSession group, IGroupChatClient client, Func<string, string> agentLabel) {
        _own = own;
        _client = client;
        _agentLabel = agentLabel;
        _subscriptions.Add(group.State.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(state => {
            if (state?.Detail.GroupId != _state?.Detail.GroupId) {
                _notice = null;
                _unconfirmed = null;
            }
            _state = state;
            Raise();
        }));
        _subscriptions.Add(own.Changed.Subscribe(_ => { if (_state is null) Raise(); }));
    }

    GroupChatState? Grouped => _disposed ? null : _state;

    public override SendAvailability Availability => Grouped is not { } state ? _own.Availability
        : !state.IsOpen ? SendAvailability.Ended
        : _sending ? SendAvailability.Sending
        : SendAvailability.Ready;

    public override bool CanAcceptText => Grouped is { } state ? state.IsOpen && !_sending : _own.CanAcceptText;

    public override string Hint => Grouped is not { } state ? _own.Hint
        : _notice ?? (Availability switch {
            SendAvailability.Ended => GroupChatCopy.Refusal(GroupChatRefusalCodes.GroupClosed, "", state.Detail.DaemonName),
            SendAvailability.Sending => "Sending…",
            _ => $"Enter sends to {MainLabel(state)} · Shift+Enter for a new line",
        });

    public override bool CanAttach => Grouped is null && _own.CanAttach;
    public override string? AttachHint => Grouped is null ? _own.AttachHint : AttachUnavailable;
    public override string? SenderUserId => _own.SenderUserId;
    public override ViewerIdentityDto? SenderIdentity => _own.SenderIdentity;
    public override bool CanInterrupt => Grouped is { } state ? RunningTurn(state) is not null : _own.CanInterrupt;
    public override string? ControlNote => Grouped is null ? _own.ControlNote : null;
    public override bool CanDiscardQueued => Grouped is null && _own.CanDiscardQueued;
    public override bool CanSendKeys => Grouped is null && _own.CanSendKeys;
    public override bool CanResubmit => Grouped is null && _own.CanResubmit;

    public override Task<bool> DiscardQueuedAsync(Guid dispatchId, CancellationToken ct) =>
        Grouped is null ? _own.DiscardQueuedAsync(dispatchId, ct) : Task.FromResult(false);

    public override Task<bool> SendKeysAsync(byte[] keys, CancellationToken ct) =>
        Grouped is null ? _own.SendKeysAsync(keys, ct) : Task.FromResult(false);

    public override Task<bool> ResubmitAsync(CancellationToken ct) => Grouped is null ? _own.ResubmitAsync(ct) : Task.FromResult(false);

    public override void ConfirmLastSend() {
        if (Grouped is null) {
            _own.ConfirmLastSend();
            return;
        }
        if (_sending || _notice != Unconfirmed) return;
        _notice = null;
        Raise();
    }

    public override async Task<ChatSendOutcome> SendAsync(string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) {
        if (Grouped is not { } state) return await _own.SendAsync(text, attachmentIds, ct);
        if (!CanAcceptText || ct.IsCancellationRequested) return ChatSendOutcome.Rejected;
        if (attachmentIds.Count > 0) return Settle(ChatSendOutcome.Rejected, AttachUnavailable);
        var groupId = state.Detail.GroupId;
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
            GroupChatCallKind.Refused => Settle(ChatSendOutcome.Rejected,
                GroupChatCopy.Refusal(call.Code, MainLabel(state), state.Detail.DaemonName) is { Length: > 0 } sentence ? sentence : null),
            GroupChatCallKind.Unknown => Settle(ChatSendOutcome.Unconfirmed, Unconfirmed),
            _ => Settle(ChatSendOutcome.Rejected, NotPermitted),
        };
    }

    public override async Task InterruptAsync(CancellationToken ct) {
        if (Grouped is not { } state) {
            await _own.InterruptAsync(ct);
            return;
        }
        if (RunningTurn(state) is not { } turn || ct.IsCancellationRequested) return;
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
