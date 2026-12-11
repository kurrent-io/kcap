namespace Capacitor.Cli.Ide;

/// <param name="Runner">A runner's name from <c>agents/prepare_start</c>.</param>
/// <param name="Local">The runner's <c>local</c> from <c>agents/prepare_start</c>: this machine's daemon and a remote one can
/// share a name.</param>
/// <param name="Repository">The checkout to start in, on the runner.</param>
/// <param name="BaseRef">A branch, tag or commit to start the worktree from; absent starts from the checkout's HEAD.</param>
/// <param name="Model">Absent or empty starts the vendor's default.</param>
/// <param name="PermissionMode">For <c>claude</c>; absent or blank starts in <c>manual</c>, as the desktop does.</param>
/// <param name="CodexSandbox">For <c>codex</c>, with <c>CodexApproval</c>; both absent take the daemon's default.</param>
/// <param name="Attachments">Paths of files on this machine, uploaded before the launch.</param>
/// <param name="Visibility"><c>none</c> or <c>org</c>; absent leaves the agent to its owner.</param>
/// <param name="Resume">Starts an ended session again where it ran, in place of a runner, repository and vendor, which it
/// takes from the session. It sends the prompt alone.</param>
/// <param name="NextWork">Starts a next-work item beside an ordinary start, on a checkout <c>agents/prepare_next_work</c>
/// offered. The server claims the item for the agent, or refuses the start with the claim's code.</param>
internal sealed record StartAgentParams(
    string? Runner,
    bool? Local,
    string? Repository,
    string? Vendor,
    string? BaseRef,
    string? Model,
    string? Effort,
    string? PermissionMode,
    string? CodexSandbox,
    string? CodexApproval,
    string? AccountId,
    string? Prompt,
    string[]? Attachments,
    string? Visibility,
    StartResume? Resume = null,
    StartNextWork? NextWork = null);

/// <param name="TargetKey">A work item's or loose end's key from next work, <c>wi:</c> or <c>le:</c>.</param>
internal sealed record StartNextWork(string? TargetKey);

internal sealed record PrepareNextWorkParams(string? TargetKey);

/// <param name="Refusal">Why it cannot start: <c>unavailable</c> (the server serves no next work),
/// <c>not_signed_in</c>, <c>unknown</c> (the server did not answer), <c>target_not_launchable</c>, or the server's own:
/// <c>target_not_visible</c>, <c>repo_unknown</c> or <c>no_matching_daemon</c>. With <c>no_matching_daemon</c> the
/// repository and prompt are still given, for a plain start in a checkout the client picks, which carries no claim.</param>
/// <param name="Repository">The item's repository, <c>owner/name</c>.</param>
/// <param name="Checkouts">The viewer's checkouts of it the server found, each a runner and repository to start on.</param>
/// <param name="Prompt">What the server would have the agent told; the client may edit it before it starts.</param>
/// <param name="LocalCheckout">With <c>no_matching_daemon</c>, this machine's checkout of the repository when one is
/// known: a plain start there carries no claim.</param>
internal sealed record PrepareNextWorkResult(string? Refusal, string? Repository, NextWorkCheckout[] Checkouts, string? Prompt,
    string? LocalCheckout = null);

/// <param name="Runner">The daemon's name, as <c>agents/start</c> takes it.</param>
/// <param name="Local">Whether it is this machine's daemon.</param>
/// <param name="Repository">The checkout's path on that machine.</param>
/// <param name="Vendors">The harnesses that daemon offers for it.</param>
internal sealed record NextWorkCheckout(string Runner, bool Local, string Repository, string[] Vendors);

/// <param name="SessionId">The ended session, as <c>sessions/1</c> names it.</param>
internal sealed record StartResume(string? SessionId);

internal sealed record PrepareResumeParams(string? SessionId);

/// <param name="Refusal">Why it cannot: <c>session_not_found</c> where no session you can see has that id,
/// <c>not_ended</c>, <c>not_recorded</c> (not yours, or recorded under no known store), <c>recorded_elsewhere</c>,
/// <c>server_unsupported</c>, <c>daemon_unsupported</c>, <c>daemon_on_another_server</c>, <c>unknown</c> where the server
/// or the daemon did not answer or the server cannot read a session by id, or the daemon's own refusal.</param>
internal sealed record PrepareResumeResult(bool CanResume, string? Refusal);

/// <param name="AgentId">The launch's id from here on: its entry on the agents stream, pending until the agent exists or
/// failed with the reason.</param>
internal sealed record StartAgentResult(string AgentId);

/// <summary>The data of a <c>start_refused</c> error: nothing was launched, except under <c>unconfirmed</c>.</summary>
/// <param name="Code"><c>runner_not_found</c>, <c>not_signed_in</c>, <c>attachments_unsupported</c>, <c>attachment_unreadable</c>,
/// <c>upload_failed</c>, <c>base_ref_unsupported</c> (the server would start from HEAD instead), <c>account_changed</c>
/// (another account signed in before it was sent; prepare again), <c>unconfirmed</c> (the
/// reply was lost, so the server may have started it; an agent that started appears on the agents stream), a launch
/// failure's code: <c>denied_by_owner</c>, <c>at_capacity</c>, <c>missing_base_ref</c> or <c>other</c>, for a resume
/// any refusal <c>agents/prepare_resume</c> answers, or for a next-work start <c>target_not_launchable</c> or the
/// server's claim refusal, such as <c>already_in_progress</c> or <c>requested_checkout_unavailable</c>.</param>
/// <param name="Reason">kcap's own words, for <c>upload_failed</c> and the launch failures.</param>
internal sealed record StartRefusal(string Code, string? Reason);

/// <param name="Code"><c>denied_by_owner</c>, <c>at_capacity</c>, <c>missing_base_ref</c> or <c>other</c>.</param>
/// <param name="Reason">The daemon's or the server's own words.</param>
/// <param name="Details">The engine's error and log tail, redacted, where the server keeps them.</param>
internal sealed record AgentLaunchFailure(string Code, string Reason, string? Details);
