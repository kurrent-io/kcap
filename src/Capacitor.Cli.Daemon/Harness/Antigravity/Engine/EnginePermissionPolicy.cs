namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>How the runtime answers the engine's permission prompts. Rules use the reviewer allow-list's syntax,
/// <c>action(target)</c>, so an MCP rule reads <c>mcp(server/tool)</c>; the set's own comparer decides a match.</summary>
internal sealed record EnginePermissionPolicy(bool AllowAll, IReadOnlySet<string> AllowRules) {
    public bool Allows(PendingPermission p) => AllowAll || AllowRules.Contains($"{p.Action}({p.Target})");
}
