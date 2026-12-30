using System.Text.RegularExpressions;

namespace Capacitor.App.ViewModels;

public static partial class HandoffFailureText {
    public const string StartChanged =
        "The branch changed after it was checked, so nothing was started. Send again.";
    public const string SourceUnavailable =
        "This session can't be continued any more. Check that you can still open it, or start a new session.";
    public const string InvalidHandoff =
        "Your local kcap daemon couldn't continue this session, so nothing was started. Update kcap and try again.";
    public const string RepoMismatch =
        "The checkout on this machine is for a different repository. Choose a checkout of the original repository and try again.";
    public const string RepoNotAllowed =
        "The local daemon isn't allowed to use that checkout. Choose an allowed checkout or update the machine's allowed repositories.";
    public const string NotOwner = "Only this machine's owner can continue a session on it.";
    public const string Generic = "Couldn't continue this session. Try again.";

    public static string For(string? reason) {
        if (string.IsNullOrWhiteSpace(reason)) return Generic;
        var match = CodePrefix().Match(reason);
        var code = match.Success ? match.Groups["code"].Value : null;
        switch (code) {
            case "handoff_start_changed": return StartChanged;
            case "handoff_source_unavailable": return SourceUnavailable;
            case "invalid_handoff": return InvalidHandoff;
            case "handoff_unsupported_daemon": return HandoffComposerViewModel.DaemonTooOld;
            case "handoff_not_owner": return NotOwner;
            case Cli.Core.LocalIpc.HandoffRefusals.RepoMismatch: return RepoMismatch;
            case Cli.Core.LocalIpc.HandoffRefusals.RepoNotAllowed: return RepoNotAllowed;
        }
        return HomeViewModel.FriendlyLaunchFailure(reason, Generic);
    }

    /// A resume that did not work, worded as what the next Send does. <paramref name="launchAccepted"/> is false for a
    /// launch the server turned away at once.
    public static string ForResume(string? reason, bool launchAccepted) =>
        RulesOutResume(reason, launchAccepted)
            ? $"Couldn't resume this session here ({ResumeReason(reason)}). Send again to continue in a new session."
            : Code(reason) is SourceActive or SourceReserved
                ? $"Couldn't resume this session yet ({ResumeReason(reason)}). Try again in a moment."
                : For(reason);

    /// Whether the next Send starts a new session instead. A launch turned away at once rules a resume out only when
    /// the resume itself was refused: otherwise, such as when the server could not be reached, nothing was tried.
    public static bool RulesOutResume(string? reason, bool launchAccepted) =>
        !RefusesOnlyForNow(reason)
     && (launchAccepted || Code(reason) is { } code && (code.StartsWith("resume_", StringComparison.Ordinal) || code == OwnerDenied));

    /// A refusal that ends by itself: the session is still running, such as while a stop is ending its agent, another
    /// resume or hand-off of it is under way, or the daemon is full, which a new session would run into too.
    public static bool RefusesOnlyForNow(string? reason) =>
        Code(reason) is SourceActive or SourceReserved
     || reason is not null && LaunchFailureReasons.Code(reason) == LaunchFailureReasons.AtCapacity;

    const string OwnerDenied  = "launch_denied_by_owner";
    const string SourceActive = Cli.Core.LocalIpc.ResumeInPlaceRefusals.SourceActive;
    internal const string SourceReserved = "resume_source_reserved";

    static string? Code(string? reason) =>
        reason is not null && CodePrefix().Match(reason) is { Success: true } match ? match.Groups["code"].Value : null;

    static string ResumeReason(string? reason) {
        if (string.IsNullOrWhiteSpace(reason)) return "it didn't start";
        return Code(reason) switch {
            SourceActive                   => "it's still active",
            SourceReserved                 => "it's being resumed or handed off elsewhere",
            "resume_unsupported_daemon"    => "your local kcap daemon can't resume sessions yet",
            "resume_directory_missing"     => "its directory is gone",
            "resume_directory_not_allowed" => "your local kcap daemon isn't allowed to work in its directory",
            "resume_failed"                => "the agent couldn't pick it up",
            "resume_other_machine" or "resume_not_resumable" or "resume_store_changed" or "resume_unsupported_vendor"
             or "resume_invalid" or "resume_not_owner" or "resume_source_unavailable" => "what it ran under isn't available here",
            OwnerDenied => "that machine's consent policy refused the launch",
            _ => "the agent couldn't start",
        };
    }

    // SignalR delivers a hub's refusal behind its own "… on the server. HubException: " lead.
    [GeneratedRegex("(?:^|HubException: )(?<code>[a-z][a-z0-9]*(?:_[a-z0-9]+)+)(?::|$)")]
    private static partial Regex CodePrefix();
}
