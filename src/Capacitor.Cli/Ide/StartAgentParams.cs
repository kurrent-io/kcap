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
    StartResume? Resume = null);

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
/// failure's code: <c>denied_by_owner</c>, <c>at_capacity</c>, <c>missing_base_ref</c> or <c>other</c>, or for a resume
/// any refusal <c>agents/prepare_resume</c> answers.</param>
/// <param name="Reason">kcap's own words, for <c>upload_failed</c> and the launch failures.</param>
internal sealed record StartRefusal(string Code, string? Reason);

/// <param name="Code"><c>denied_by_owner</c>, <c>at_capacity</c>, <c>missing_base_ref</c> or <c>other</c>.</param>
/// <param name="Reason">The daemon's or the server's own words.</param>
/// <param name="Details">The engine's error and log tail, redacted, where the server keeps them.</param>
internal sealed record AgentLaunchFailure(string Code, string Reason, string? Details);
