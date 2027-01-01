using System.Windows.Input;
using Capacitor.App.Services;
using Capacitor.Cli.Core.WorkItems;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The composer's channel to the agent. The terminal channel commits when the paste is accepted; the
/// frame channel when the daemon's ack arrives — that difference lives in SendAsync alone.
public abstract class ChatInput : ReactiveObject, IDisposable {
    /// The hint while Send is open. The composer carries it as the input's help text, not on screen.
    internal const string ReadyHint = "Enter sends · Shift+Enter for a new line";

    public abstract SendAvailability Availability { get; }
    public abstract bool CanAcceptText { get; }
    public abstract string Hint { get; }
    /// Restores a channel whose availability is <see cref="SendAvailability.Reattach"/>; null when it cannot.
    internal virtual ICommand? ReattachCommand => null;
    /// False carries its reason in <see cref="AttachHint"/>.
    public abstract bool CanAttach { get; }
    public abstract string? AttachHint { get; }
    /// The authenticated sender captured by a remote send; null when the channel cannot establish it.
    public virtual string? SenderUserId => null;
    public virtual ViewerIdentityDto? SenderIdentity => SenderUserId is { Length: > 0 } id ? new() { UserId = id } : null;
    /// Acceptance may clear the composer; an unconfirmed delivery must await transcript evidence.
    public abstract Task<ChatSendOutcome> SendAsync(string text, IReadOnlyList<string> attachmentIds, CancellationToken ct);
    /// The caller has transcript evidence for its latest send. Older receipts must not clear a
    /// newer send's delivery notice.
    public virtual void ConfirmLastSend() { }
    public virtual bool CanInterrupt => false;
    /// How the viewer's messages reach the agent and, when they may not press its keys, why; null when nothing applies.
    public virtual string? ControlNote => null;
    public virtual Task InterruptAsync(CancellationToken ct) => Task.CompletedTask;
    /// Whether a row the server holds can be dropped from its queue through this channel.
    public virtual bool CanDiscardQueued => false;
    public virtual Task<QueuedDiscard> DiscardQueuedAsync(Guid dispatchId, CancellationToken ct) => Task.FromResult(QueuedDiscard.Kept);
    /// Raw keys in one write, not a paste: a terminal menu reads keystrokes, and bracketed paste would
    /// land as text.
    public virtual Task<bool> SendKeysAsync(byte[] keys, CancellationToken ct) => Task.FromResult(false);
    /// Asks the agent's daemon to sign a lapsed Claude back in. True when the daemon typed what the screen asked for.
    public virtual Task<bool> ConfirmSignInAsync(CancellationToken ct) => Task.FromResult(false);
    public virtual bool CanSendKeys => false;
    /// Whether <see cref="ResubmitAsync"/> can press Enter in the agent's composer.
    public virtual bool CanResubmit => false;
    /// Whether the agent's daemon pastes what this channel sends into its terminal and presses Enter, again when no
    /// turn follows, so the pane has no Enter of its own to add.
    public virtual bool DaemonSubmits => false;
    /// Presses Enter once more for the latest send, whose own Enter the agent may have taken as a
    /// newline. False when nothing was pressed.
    public virtual Task<bool> ResubmitAsync(CancellationToken ct) => Task.FromResult(false);
    public abstract void Dispose();
}
