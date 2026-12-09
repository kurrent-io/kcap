using System.Windows.Input;
using Capacitor.App.Services;

namespace Capacitor.App.ViewModels;

/// The Terminal tab's own notice for each terminal state, in the session banner's vocabulary. A
/// read-write attach and a session with no terminal show none.
public static class TerminalNotices {
    public static SessionConnectionPresentation? For(TerminalSessionState state, ICommand reattach, ICommand detach,
            ICommand retryResolve) => state switch {
        { Phase: TerminalSessionPhase.Resolving or TerminalSessionPhase.Connecting } =>
            SessionConnectionPresentation.ConnectingToTerminal,
        { Phase: TerminalSessionPhase.Resuming } =>
            new("Resuming this session…", "The daemon restarted. The agent comes back on its own.", true),
        // The only explanation for dead keystrokes, and Detach is the only action such a session has.
        { Phase: TerminalSessionPhase.Attached, ReadOnly: true } =>
            new("Read-only terminal", state.Detail ?? "", false, "Detach", detach),
        { Phase: TerminalSessionPhase.Detached } => new("Detached from the terminal", "", false, "Reattach", reattach),
        { Phase: TerminalSessionPhase.Failed } =>
            new("Terminal connection failed", AttachFailureText(state.Detail), false, "Reattach", reattach),
        { Phase: TerminalSessionPhase.NotFound } => new("Session not found", "", false, "Retry", retryResolve),
        { Phase: TerminalSessionPhase.Interrupted } => NotResumed(state.Detail),
        { Phase: TerminalSessionPhase.Exited } => new($"Session exited (code {state.ExitCode})", "", false, IsPlain: true),
        { Phase: TerminalSessionPhase.SessionEnded } => new("This session has ended.", "", false, IsPlain: true),
        _ => null,
    };

    internal static string AttachFailureText(string? detail) => detail switch {
        TerminalTabViewModel.LostConnection => "The terminal lost its connection to the daemon.",
        TerminalTabViewModel.DidNotResume => TerminalTabViewModel.DidNotResume,
        _ => "Couldn’t connect to the session’s terminal. Try reattaching.",
    };

    /// A session a daemon restart stopped and did not resume: it has no process, so neither its
    /// terminal nor its chat has anything to wait for.
    public static SessionConnectionPresentation NotResumed(string? reason) =>
        new("This session wasn’t resumed", InterruptedDetail(reason), false) { IsInterrupted = true };

    public static string InterruptedDetail(string? reason) =>
        (InterruptionReasons.Describe(reason) ?? "The daemon restarted without resuming this session") +
        ". Retry it with `kcap agent resume`, or stop it to discard it.";
}
