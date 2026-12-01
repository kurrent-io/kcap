namespace Capacitor.Cli.Daemon.Services;

/// <summary>What a runtime factory guarantees about a <c>read_only</c> launch.</summary>
/// <param name="EnforcesReadOnly">Set only when all three hold for the read-only launch: no writing tool or command runs
/// without at least the human card, the vendor is forced into its asking mode so every write raises a request the
/// daemon sees, and no MCP server but the launch's reserved one is reachable. Advertised as
/// <c>ask-read-only/1</c>.</param>
/// <param name="AppliesLive">The running process takes a posture change without a relaunch. Advertised as
/// <c>posture-live/1</c>, and only beside <paramref name="EnforcesReadOnly"/>.</param>
internal sealed record AgentPostureEnforcement(bool EnforcesReadOnly, bool AppliesLive) {
    public static readonly AgentPostureEnforcement None = new(false, false);
}
