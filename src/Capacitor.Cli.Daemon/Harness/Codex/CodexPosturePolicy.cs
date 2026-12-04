using Capacitor.Cli.Core;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// Single source of truth for the caller-selected Codex launch posture: eligibility + token
/// validation (<see cref="RejectionReason"/>, consumed by the orchestrator's pre-flight guard) and
/// effective resolution (<see cref="Resolve"/>, consumed by <see cref="CodexLauncher.BuildArgs"/>
/// AND by the launch path that stamps the applied pair onto the AgentInstance, so the registration
/// echo can never diverge from the argv).
///
/// Selection applies ONLY to interactive daemon-owned-worktree launches. A borrowed cwd is the
/// user's real checkout and is always read-only, with approvals off for a borrowed reviewer; a
/// review launch in an owned worktree always runs on Codex auto-review. Those values are guarantees,
/// not preferences, so a posture supplied for either fails the launch rather than being silently
/// dropped or honoured.
/// </summary>
internal static class CodexPosturePolicy {
    static readonly HashSet<string> Sandboxes = new(StringComparer.Ordinal) {
        "read-only", "workspace-write", "danger-full-access"
    };

    static readonly HashSet<string> Approvals = new(StringComparer.Ordinal) {
        "untrusted", "on-request", "never"
    };

    /// <summary>Coded rejection for an ineligible or malformed posture block; <c>null</c> when the
    /// launch may continue — which includes every posture-less launch, whatever its shape.</summary>
    public static string? RejectionReason(LaunchAgentCommand cmd) {
        if (cmd.CodexPosture is not { } posture) return null;

        if (!string.Equals(cmd.Vendor, "codex", StringComparison.OrdinalIgnoreCase))
            return $"codex_posture_wrong_vendor: a Codex launch posture was supplied for vendor '{cmd.Vendor}' — "
                 + "the posture block applies only to Codex launches.";

        // The agent posture owns a read-only launch's pair; a caller pair beside it would be silently overridden. The pair
        // the daemon recorded for that posture, which its own resume and continue fallback send back, overrides nothing.
        if (cmd.Posture == AgentPostures.ReadOnly
         && ((posture.Sandbox, posture.Approval) != ReadOnly || posture.ApprovalsReviewer is not null))
            return "codex_posture_conflict: a read-only agent runs in Codex's read-only sandbox, so it cannot also carry a "
                 + "Codex launch posture.";

        // Positive eligibility: anything that is not an interactive launch is rejected, so a value
        // outside the known enum (LaunchKind crosses the wire as a number) cannot deserialize into
        // something that merely fails both `is ReviewFlow` and `is Review` and then gets treated as
        // interactive. Known kinds keep their specific diagnostic.
        if (cmd.Kind != LaunchKind.Default)
            return "codex_posture_not_overridable: " + cmd.Kind switch {
                LaunchKind.ReviewFlow => "review-flow reviewers run unattended, so their approval policy is "
                                       + "daemon-derived and cannot be overridden.",
                LaunchKind.Review     => "PR-review launches use a fixed posture; selection applies only to "
                                       + "interactive launches.",
                _                     => $"launch kind '{cmd.Kind}' is not an interactive launch; posture "
                                       + "selection applies only to interactive launches."
            };

        if (cmd.Borrowed)
            return "codex_posture_not_overridable: a borrowed launch runs in the requester's real checkout and "
                 + "is always read-only, so its posture is daemon-derived and cannot be overridden.";

        if (string.IsNullOrWhiteSpace(posture.Sandbox) || string.IsNullOrWhiteSpace(posture.Approval))
            return "codex_posture_invalid: a posture block must carry both a sandbox and an approval policy.";

        if (!Sandboxes.Contains(posture.Sandbox))
            return $"codex_posture_invalid: unknown sandbox '{posture.Sandbox}'. "
                 + "Valid values: read-only, workspace-write, danger-full-access.";

        if (string.Equals(posture.Approval, "on-failure", StringComparison.Ordinal))
            return "codex_posture_invalid: approval policy 'on-failure' is deprecated upstream and not supported.";

        if (!Approvals.Contains(posture.Approval))
            return $"codex_posture_invalid: unknown approval policy '{posture.Approval}'. "
                 + "Valid values: untrusted, on-request, never.";

        if (posture.ApprovalsReviewer is null or CodexApprovalsReviewers.User)
            return null;

        if (posture.ApprovalsReviewer != CodexApprovalsReviewers.AutoReview)
            return $"codex_posture_invalid: unknown approvals reviewer '{posture.ApprovalsReviewer}'. "
                 + "Valid values: user, auto_review.";

        // Under `never` no approval is ever raised, so the reviewer would be a choice that does nothing.
        if (posture.Approval == "never")
            return "codex_posture_invalid: approvals reviewer 'auto_review' needs an approval policy that raises "
                 + "requests; 'never' raises none.";

        return null;
    }

    /// <summary>The reviewer the caller selected, or null to leave Codex's own configuration in charge.
    /// Only a validated interactive posture can carry one.</summary>
    public static string? Reviewer(CodexLaunchPosture? posture) =>
        posture?.ApprovalsReviewer is CodexApprovalsReviewers.AutoReview or CodexApprovalsReviewers.User
            ? posture.ApprovalsReviewer
            : null;

    /// <summary>The effective reviewer: the selected one on an interactive launch, Codex's auto-review
    /// for a PR review or review-flow reviewer in an owned worktree, else null. A borrowed reviewer gets
    /// none: approvals are off there, and auto-review could approve a write into the user's checkout.</summary>
    public static string? Reviewer(WorkLocation work, bool isReview, bool isReviewFlow, CodexLaunchPosture? posture) =>
        posture is not null
            ? Reviewer(posture)
            : (isReview || isReviewFlow) && work != WorkLocation.BorrowedCwd
                ? CodexApprovalsReviewers.AutoReview
                : null;

    /// <summary>Whether an applied pair takes away what the permission bridge guards: it can never prompt under
    /// <c>never</c>, and <c>danger-full-access</c> reaches outside the worktree. A read-only agent's approvals are off by
    /// design, with nothing to ask for.</summary>
    public static bool DefeatsTheBridge((string Sandbox, string Approval) applied, string? agentPosture) =>
        !(agentPosture == AgentPostures.ReadOnly && applied == ReadOnly)
     && (applied.Approval == "never" || applied.Sandbox == "danger-full-access");

    /// <summary>A read-only agent's pair. Approvals stay off, so nothing can ask its way out of the sandbox.</summary>
    public static readonly (string Sandbox, string Approval) ReadOnly = ("read-only", "never");

    /// <summary>The effective sandbox/approval pair: <see cref="ReadOnly"/> for a read-only agent, else the selected
    /// posture when one is present, else the derived containment defaults. Callers establish eligibility via
    /// <see cref="RejectionReason"/> before passing a non-null posture.</summary>
    public static (string Sandbox, string Approval) Resolve(
            WorkLocation work, bool isReviewFlow, CodexLaunchPosture? posture, string agentPosture) =>
        agentPosture == AgentPostures.ReadOnly ? ReadOnly
        : posture is not null
            ? (posture.Sandbox, posture.Approval)
            : work == WorkLocation.BorrowedCwd
                ? ("read-only", isReviewFlow ? "never" : "on-request")
                : ("workspace-write", "on-request");
}
