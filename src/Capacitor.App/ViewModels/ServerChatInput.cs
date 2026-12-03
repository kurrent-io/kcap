using System.Reactive.Disposables;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The composer channel for a session on another machine: one hub call per send, accepted when
/// the hub takes it. A refused send answers nothing on the wire, so acceptance is the hub's and
/// delivery is the transcript's — the same unconfirmed-until-echoed rule as the local frame.
internal sealed class ServerChatInput : ChatInput {
    const string Unconfirmed = "delivery unconfirmed — check the chat before sending again";
    const string InterruptUnconfirmed = "interrupt delivery unconfirmed — check the agent's terminal";
    const string InterruptDenied = "you cannot interrupt this session";
    /// The listing does not say whether a session ran live or came in through a history import, so
    /// the hint names both rather than calling an imported one ended.
    internal const string EndedHint = "This session ended or was imported. Its recorded history is read-only.";
    internal const string DaemonDownHint = "Its daemon is not running. Start it to message this session.";

    readonly string _agentId;
    readonly IServerLane _lane;
    readonly bool _hasTerminal;
    readonly CompositeDisposable _subscriptions = new();
    ServerLaneState _laneState = ServerLaneState.Dormant;
    SessionAccessState _access = SessionAccessState.Establishing;
    ChatSessionInfo? _session;
    bool _sending;
    bool _disposed;
    ViewerIdentityDto? _senderIdentity;
    AgentViewerAccess _viewer = AgentViewerAccess.Unrestricted;
    bool _hasConnected;
    bool _attachable;
    string? _notice;
    // Bumped by every send and availability change, so an interrupt reply that lands after one of
    // them leaves the newer hint alone.
    int _noticeVersion;

    public ServerChatInput(string agentId, IServerLane lane, IObservable<SessionAccessState> access, IObservable<ChatSessionInfo> session, bool hasTerminal,
            IObservable<ViewerIdentityDto?>? senderIdentity = null, IObservable<AgentViewerAccess>? viewer = null,
            IObservable<bool>? attachable = null) {
        _agentId = agentId;
        _lane = lane;
        _hasTerminal = hasTerminal;
        _subscriptions.Add(lane.Status.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(s => Apply(() => {
            _laneState = s.State;
            if (s.State == ServerLaneState.Connected) _hasConnected = true;
            else _senderIdentity = null;
        })));
        _subscriptions.Add(access.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(a => Apply(() => _access = a)));
        _subscriptions.Add(session.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(i => Apply(() => _session = i)));
        if (attachable is not null)
            _subscriptions.Add(attachable.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(a => Apply(() => _attachable = a)));
        if (viewer is not null)
            _subscriptions.Add(viewer.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(v => Apply(() => _viewer = v)));
        // The token subject belongs to its issuer; the identity endpoint names the server's actor and aliases.
        if (senderIdentity is not null)
            _subscriptions.Add(senderIdentity.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(identity => Apply(() => {
                _senderIdentity = (!_hasConnected || _laneState == ServerLaneState.Connected)
                    && identity is { UserId.Length: > 0 }
                        ? identity with { Ids = Array.AsReadOnly(identity.Ids.ToArray()) }
                        : null;
            })));
    }

    void Apply(Action update) {
        var before = Availability;
        update();
        if (Availability != before) {
            _notice = null;
            _noticeVersion++;
        }
        Raise();
    }

    public override SendAvailability Availability =>
        _disposed || _session?.Ended == true ? SendAvailability.Ended
        : _laneState != ServerLaneState.Connected || _access != SessionAccessState.Established ? SendAvailability.Connecting
        : _sending ? SendAvailability.Sending
        : _session?.Status is "Running" or "Idle" ? SendAvailability.Ready
        : SendAvailability.Connecting;

    public override bool CanAcceptText => Availability == SendAvailability.Ready && _viewer.CanSend;
    public override ViewerIdentityDto? SenderIdentity => !_disposed && _laneState == ServerLaneState.Connected
        && _access == SessionAccessState.Established ? _senderIdentity : null;
    public override string? SenderUserId => SenderIdentity?.UserId;
    public override bool CanDiscardQueued => !_disposed && _laneState == ServerLaneState.Connected && _access == SessionAccessState.Established;

    public override async Task<QueuedDiscard> DiscardQueuedAsync(Guid dispatchId, CancellationToken ct) {
        if (!CanDiscardQueued || ct.IsCancellationRequested) return QueuedDiscard.Kept;
        try {
            var outcome = await _lane.DiscardQueuedInputAsync(_agentId, dispatchId, ct);
            if (outcome.Result == HubCallResult.Ok) return QueuedDiscard.Discarded;
            if (IsAlreadyTaken(outcome)) return QueuedDiscard.Taken;
            Console.Error.WriteLine($"kcap: discard {dispatchId} failed: {outcome.Result}: {outcome.Reason}");
            return QueuedDiscard.Kept;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return QueuedDiscard.Kept; }
        catch (Exception ex) {
            Console.Error.WriteLine($"kcap: discard {dispatchId} failed: {ex.Message}");
            return QueuedDiscard.Kept;
        }
    }

    /// A hosted agent's refusal only. An attached agent's is worded differently and keeps the row: its later delivery
    /// state, a rejection among them, still has to reach the sender.
    static bool IsAlreadyTaken(HubCallOutcome outcome) =>
        outcome is { Result: HubCallResult.Failed, Reason: { } reason } && reason.Contains(AlreadyTaken, StringComparison.Ordinal);

    internal const string AlreadyTaken = "The agent already has that message";

    /// Escape is a PTY keystroke; a frame-driven harness has nothing it would reach. An attached session's mod takes it
    /// as an interrupt.
    public override bool CanInterrupt => (_hasTerminal || _session?.ModInterrupts == true) && CanAcceptText && _viewer.CanPressKeys;

    public override string? ControlNote => _disposed || Availability == SendAvailability.Ended ? null
        : _viewer.InputHeld ? $"{_viewer.ApprovalMode}. {AgentViewerAccess.HeldReason}"
        : _viewer.ApprovalMode;

    public override string Hint => _notice
        ?? (Availability == SendAvailability.Ready && !_viewer.CanSend ? AgentViewerAccess.ViewOnlyReason : null)
        ?? Availability switch {
            SendAvailability.Ready   => "Enter sends · Shift+Enter for a new line",
            SendAvailability.Sending => "Sending…",
            SendAvailability.Ended   => EndedHint,
            _ when _session?.Status == AgentRow.DaemonDownStatus => DaemonDownHint,
            _                        => "Connecting to the session…",
        };

    /// The remote daemon fetches the files with its own credential, so only a daemon of the viewer's
    /// own whose build fetches on dispatched input is offered them.
    public override bool CanAttach => _attachable && CanAcceptText;
    public override string? AttachHint => CanAttach ? null
        : !_attachable ? AttachUnavailable
        : Hint;

    internal static readonly string AttachUnavailable =
        $"attachments need a session kcap started on one of your machines, running kcap {LaunchAttachments.MinDaemonVersion} or later";

    public override async Task<ChatSendOutcome> SendAsync(string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) {
        if (_disposed || !CanAcceptText || ct.IsCancellationRequested) return ChatSendOutcome.Rejected;
        if (attachmentIds.Count > 0 && !CanAttach) return Settle(ChatSendOutcome.Rejected, AttachHint);
        _sending = true; _notice = null; _noticeVersion++; Raise();
        HubCallOutcome outcome;
        try {
            outcome = await _lane.SendUserInputAsync(_agentId, text, attachmentIds, ct);
        } catch (Exception) {
            return Settle(ChatSendOutcome.Unconfirmed, Unconfirmed);
        }
        return outcome.Result switch {
            HubCallResult.Ok     => Settle(ChatSendOutcome.Accepted, null),
            HubCallResult.Denied => Settle(ChatSendOutcome.Rejected,
                WireTokens.IsQuestionPending(outcome.Reason) ? AgentViewerAccess.QuestionPendingNote : "you cannot message this session"),
            _                    => Settle(ChatSendOutcome.Unconfirmed, Unconfirmed),
        };
    }

    /// The hub taking the key proves nothing about the agent stopping, so only a refusal or an
    /// unknown outcome is worth a hint; a later success clears just that hint.
    public override async Task InterruptAsync(CancellationToken ct) {
        if (!CanInterrupt || ct.IsCancellationRequested) return;
        var version = _noticeVersion;
        string? notice;
        try {
            var outcome = await _lane.SendSpecialKeyAsync(_agentId, SpecialKeys.Escape, ct);
            notice = outcome.Result switch {
                HubCallResult.Ok     => null,
                HubCallResult.Denied => WireTokens.IsQuestionPending(outcome.Reason) ? AgentViewerAccess.QuestionPendingNote : InterruptDenied,
                _                    => InterruptUnconfirmed,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) {
            Console.Error.WriteLine($"kcap: composer interrupt failed: {ex.Message}");
            notice = InterruptUnconfirmed;
        }
        if (_disposed || version != _noticeVersion) return;
        if (notice is null && _notice is not (InterruptUnconfirmed or InterruptDenied or AgentViewerAccess.QuestionPendingNote)) return;
        _notice = notice;
        Raise();
    }

    ChatSendOutcome Settle(ChatSendOutcome outcome, string? notice) {
        if (_disposed) return outcome;
        _sending = false; _notice = notice; _noticeVersion++; Raise();
        return outcome;
    }

    public override void ConfirmLastSend() {
        if (_disposed || _sending || _notice != Unconfirmed) return;
        _notice = null;
        Raise();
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
    }
}
