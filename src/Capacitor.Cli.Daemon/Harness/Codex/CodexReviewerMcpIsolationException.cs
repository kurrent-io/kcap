namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// Thrown by <see cref="CodexLauncher"/> when the MCP servers a review-flow reviewer or a read-only agent would load
/// cannot be enumerated, so disabling them cannot be proven. The launch fails closed: the orchestrator catches this
/// type and emits <c>LaunchFailed</c> with its message and the same cleanup as
/// <see cref="CodexHooksNotInstalledException"/>.
/// </summary>
internal sealed class CodexReviewerMcpIsolationException(string message) : Exception(message);
