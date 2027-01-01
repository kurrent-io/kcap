using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// An outgoing message stays here until the transcript acknowledges it. Transport acceptance
/// alone does not mean the runtime has started consuming a prompt queued behind its current turn.
/// The staged files stay here after the tray drops them, so a refusal can put the same chips back.
public sealed class QueuedChatMessage(string text, int composerEdits, int generation, long? offset, IReadOnlyList<Guid> attachmentIds) : ReactiveObject {
    public const string AwaitingPickupNote = "The agent reads it when its current step ends";
    public const string AttachmentsOnlyText = "Attachments only";
    public const string IdlePickupNote = "The agent is not in a step";
    public const string UnknownPickupNote = "Waiting for delivery confirmation from the agent";
    public const string NotCancelledDiscardTip = "Stop tracking this message. It is not cancelled: the agent may still receive it.";
    public const string NotPickedUpDiscardTip = "Put this message back in the composer to send it again. It is not cancelled: the agent may still receive it.";
    public const string NotPickedUpNote = "The agent hasn't picked this up. Check its terminal, then send it again or discard it";
    public const string NotPickedUpHeldNote = "The agent hasn't picked this up. Check its terminal, then discard it and send it again";
    public const string ReturnedNote = "This message was not confirmed while the agent reconnected. Check the chat before sending it again.";

    public string Text { get; } = text;
    /// The server's queue item carries no attachments, so a prompt that was only files arrives
    /// with empty text.
    public string DisplayText => string.IsNullOrWhiteSpace(Text) ? AttachmentsOnlyText : Text;
    public IReadOnlyList<Guid> AttachmentIds { get; } = attachmentIds;
    /// The chips this send took out of the tray. Empty for a row the server listed that this pane did not send.
    /// Acknowledgment drops them: a refusal is the only reason they are still here.
    internal IReadOnlyList<StagedAttachment> Files { get => _files; init => _files = value; }
    IReadOnlyList<StagedAttachment> _files = [];
    internal void ReleaseFiles() => _files = [];
    internal bool RefusalNoted { get; set; }
    internal int ComposerEdits { get; } = composerEdits;
    internal bool Acknowledged { get; set; }
    /// Own sends are numbered in the order they were handed to the channel. The file offset
    /// stays put until the transcript grows, so two sends can share a baseline.
    internal int SendOrder { get; set; }
    internal bool SentIdle { get; set; }
    internal bool IsSlashCommand =>
        AttachmentIds.Count == 0 && Normalize(Text) is ['/', ..] command && !command.Contains('\n');
    internal ViewerIdentityDto? SenderIdentity { get; init; }
    int _generation = generation;
    long? _offset = offset;
    internal bool HasBaseline => _offset.HasValue;
    internal long? Baseline => _offset;

    public bool IsUnconfirmed {
        get;
        private set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(ShowsUnconfirmed));
            this.RaisePropertyChanged(nameof(IsAwaitingPickup));
            this.RaisePropertyChanged(nameof(PickupNote));
        }
    }

    bool? _agentIdle;
    public bool CanDiscard {
        get;
        private set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
        }
    }
    /// The agent is idle and the channel can take text, so this row can be delivered instead of waiting.
    public bool CanSendNow {
        get;
        private set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
        }
    }

    /// Which wait the row describes. A channel that is still delivering the last paste is not a step. The server's
    /// word on a message to an attached agent outranks what this pane can tell. A row the server holds has no
    /// Send again: a second copy would be the one its echo leaves pending.
    public string? PickupNote => DeliveryState is not null
        ? IsSettled ? null : DeliveryNote
        : !IsAwaitingPickup ? null : IsNotPickedUp ? IsServerHeld ? NotPickedUpHeldNote : NotPickedUpNote : _agentIdle switch {
            true => IdlePickupNote,
            false => AwaitingPickupNote,
            null => UnknownPickupNote,
        };

    /// <param name="canDiscard">Whether a row no server holds can be dropped from the strip.</param>
    /// <param name="canDiscardHeld">Whether the channel can ask the server to drop a row it holds.</param>
    internal void SetPickup(bool? agentIdle, bool canSend, bool canDiscard, bool canDiscardHeld) {
        var idleChanged = _agentIdle != agentIdle;
        _agentIdle = agentIdle;
        // The server retires the oldest pending dispatch an echo matches, so a second copy of a
        // held prompt would be the one left pending. A held row can only be discarded.
        CanSendNow = canSend && !IsForeign && !Acknowledged && AttachmentIds.Count == 0 && !IsServerHeld;
        CanDiscard = !Acknowledged && (IsServerHeld ? canDiscardHeld : canDiscard);
        if (idleChanged) this.RaisePropertyChanged(nameof(PickupNote));
    }

    /// An own send the channel accepted but the transcript has not echoed: the runtime reads a
    /// prompt queued behind its current turn only when that turn's step ends.
    public bool IsAwaitingPickup => !IsForeign && !IsUnconfirmed;

    /// In the server's queue now, so only the server can retire it.
    internal bool IsServerHeld => IsForeign || DispatchId is not null && _serverListed;

    internal void MarkUnconfirmed() => IsUnconfirmed = true;

    /// When the agent was last seen not working with this row unechoed; null while it works.
    internal long? IdleSince { get; set; }
    /// Enter has been pressed once more for this row.
    internal bool Resubmitted { get; set; }
    /// The agent was seen idle at this row's send or while it waited unechoed.
    internal bool SawIdle { get; set; }
    /// The agent started a turn after this row was sent, so its Enter landed even if no echo matches.
    /// A turn cannot be tied to one send: this only withholds the pickup handling, never acknowledges.
    internal bool TurnSeen { get; set; }

    /// The agent sat idle without echoing this row, even after a second Enter.
    public bool IsNotPickedUp {
        get;
        private set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(PickupNote));
            this.RaisePropertyChanged(nameof(DiscardTip));
        }
    }

    internal void MarkNotPickedUp() => IsNotPickedUp = true;

    /// The server's id for this prompt once it has listed it; null until then.
    internal Guid? DispatchId { get; private set; }
    bool _serverListed;

    /// The server dropped it because the agent echoed it, the daemon refused it, someone discarded
    /// it or the run ended. Only an echo here can tell delivery from the rest.
    internal void MarkUnlisted() {
        if (!_serverListed) return;
        _serverListed = false;
        MarkUnconfirmed();
    }
    /// A server entry unmatched to this pane's sends. Its originating client is unknown.
    public bool IsForeign { get; private init; }

    string? _deliveryReason;
    internal string? DeliveryReason => _deliveryReason;

    /// Where the server says the message stands. Null while a hosted send is still in flight; a refusal
    /// is <c>rejected</c>, for a hosted agent as well as an attached one.
    internal string? DeliveryState { get; private set; }
    public string? DeliveryNote => AttachedAgentCopy.Delivery(DeliveryState, _deliveryReason);
    /// Delivered or not, as far as the server can tell: a notice, no longer a message waiting for the agent.
    public bool IsSettled => AttachedAgentCopy.IsSettled(DeliveryState);
    public bool IsDelivered => DeliveryState == "delivered";
    public bool DeliveryNeedsSender => AttachedAgentCopy.NeedsSender(DeliveryState);
    public bool ShowsUnconfirmed => IsUnconfirmed && DeliveryState is null;
    /// What a discard does. Only a message the server still holds for an attached agent can be cancelled; a hosted
    /// agent's, or one already handed to the session, can't be recalled.
    public string DiscardTip => DeliveryState == "held" ? AttachedAgentCopy.DiscardCancels
        : IsNotPickedUp ? NotPickedUpDiscardTip : NotCancelledDiscardTip;
    public bool ShowsForeignUnconfirmed => IsForeign && DeliveryState is null;

    internal void SetDelivery(string? state, string? reason) {
        var known = AttachedAgentCopy.Known(state);
        var why = known is null ? null : reason;
        if (known == DeliveryState && why == _deliveryReason) return;
        DeliveryState = known;
        _deliveryReason = why;
        this.RaisePropertyChanged(nameof(DeliveryNote));
        this.RaisePropertyChanged(nameof(IsSettled));
        this.RaisePropertyChanged(nameof(IsDelivered));
        this.RaisePropertyChanged(nameof(DeliveryNeedsSender));
        this.RaisePropertyChanged(nameof(ShowsUnconfirmed));
        this.RaisePropertyChanged(nameof(ShowsForeignUnconfirmed));
        this.RaisePropertyChanged(nameof(PickupNote));
        this.RaisePropertyChanged(nameof(DiscardTip));
    }

    internal static QueuedChatMessage FromServer(QueuedInputItem item) {
        var row = new QueuedChatMessage(item.Text, composerEdits: -1, generation: -1, offset: null, attachmentIds: []) {
            DispatchId = item.DispatchId, IsForeign = true,
        };
        row.SetDelivery(item.DeliveryState, item.DeliveryReason);
        return row;
    }

    internal void MarkQueued(Guid dispatchId) {
        if (DispatchId == dispatchId && _serverListed && !IsUnconfirmed) return;
        DispatchId = dispatchId;
        _serverListed = true;
        IsUnconfirmed = false;
        this.RaisePropertyChanged(nameof(IsAwaitingPickup));
        this.RaisePropertyChanged(nameof(PickupNote));
    }

    internal bool MatchesText(string text) => Normalize(Text) == Normalize(text);

    /// The feed line its echo landed on, once matched there.
    internal long? EchoLine { get; set; }

    /// The send that retried it, while that retry stands.
    internal QueuedChatMessage? RetriedAs { get; set; }

    /// A new transcript may contain either replayed history or the lost echo. Neither is safe
    /// evidence. Retain the message, then allow only subsequent appends in this generation.
    internal void Rebase(int generation, long? offset) {
        _generation = generation;
        _offset = offset;
        SentIdle = false;
        MarkUnconfirmed();
    }

    /// A send with no transcript to measure against yet: nothing before the transcript's first
    /// line can have been missed, so the send stays awaiting pickup.
    internal void Anchor(int generation, long offset) {
        _generation = generation;
        _offset = offset;
    }

    /// The daemon appends the trailer to a prompt that carried files, so that turn — and not the
    /// bare text, which may be replayed history — is the only receipt an attachment send has. The
    /// trailer follows the prompt untrimmed, so whatever trailing whitespace Normalize took off the
    /// sent text still stands between the two in the echo.
    internal bool Matches(string text, int generation, long offset) =>
        _generation == generation && _offset is { } baseline && offset >= baseline && IsReceipt(text);

    /// Whether a turn reads as this send's echo, in any form its receipt takes. Without a feed
    /// position to check, this is only safe for a send already acknowledged.
    internal bool MatchesEcho(string text) => MatchesText(text) || IsReceipt(text);

    bool IsReceipt(string text) {
        var sent = Normalize(Text);
        var seen = Normalize(text);
        if (AttachmentIds.Count == 0) return SamePrompt(sent, seen);
        // The receipt drops a space after the bang, and the attachment trailer follows that body.
        if (BangBody(sent) is { } sentBody && BangBody(seen) is { } seenBody)
            return HasAttachmentTail(sentBody, seenBody);
        return HasAttachmentTail(sent, seen);
    }

    static bool HasAttachmentTail(string sent, string seen) =>
        seen.Length > sent.Length
        && seen.StartsWith(sent, StringComparison.Ordinal)
        && seen.AsSpan(sent.Length).TrimStart().StartsWith(AttachmentTrailer.Prefix, StringComparison.Ordinal);

    static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

    /// A bang command's receipt drops the space the composer may have put after the bang, and a
    /// slash command's rejoins its name and trimmed arguments with a single space.
    static bool SamePrompt(string sent, string seen) =>
        sent == seen
        || BangBody(sent) is { } a && BangBody(seen) is { } b && a == b
        || SlashPrompt(sent) is { } c && SlashPrompt(seen) is { } d && c == d;

    static string? SlashPrompt(string text) {
        if (text.Length == 0 || text[0] != '/') return null;
        var separator = text.AsSpan().IndexOfAny(' ', '\t', '\n');
        return separator < 0 ? text : $"{text[..separator]} {text[(separator + 1)..].Trim()}";
    }

    static string? BangBody(string text) {
        if (text.Length == 0 || text[0] != '!') return null;
        var body = text[1..].TrimStart();
        return body.Length == 0 ? null : body;
    }
}
