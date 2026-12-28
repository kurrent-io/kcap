namespace Capacitor.Cli.Ide;

/// <param name="Reason">Why not: <c>coding_tool</c> where the tool the agent runs has none, <c>not_reported</c>
/// where nothing says whether a remote agent's tool has one, <c>attached</c> for a session
/// in its owner's own terminal, <c>participant</c> for a review or a flow participant, <c>not_yours</c> for an agent no
/// daemon of the viewer's runs, <c>in_place</c> for one working in the checkout itself rather than a worktree kcap made,
/// <c>daemon_outdated</c>, or <c>daemon_unreachable</c>.</param>
internal sealed record AgentTake(bool Ok, string? Reason = null) {
    public static readonly AgentTake Yes = new(true);

    public static AgentTake No(string reason) => new(false, reason);
}
