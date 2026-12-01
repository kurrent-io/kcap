using System.Collections.Frozen;

namespace Capacitor.Cli.Core.ContextLog;

/// <summary>Whether a tool call names the reserved context server of one launch.</summary>
public static class ContextServerTool {
    const string Prefix    = "mcp__";
    const string Separator = "__";

    /// <summary>The tools <c>kcap mcp context</c> serves.</summary>
    public static readonly FrozenSet<string> Served = new[] { ContextServerWire.ReadLog, ContextServerWire.PostReply }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>true only when the qualified name's server segment equals <paramref name="serverId"/> exactly (the agent's
    /// own per-launch id; a harness that turns '-' into '_' is matched on that same exact spelling) and the tool is one
    /// <see cref="Served"/> names. A repository server of any fixed name never matches, because no launch uses one.</summary>
    public static bool IsReserved(string? qualifiedToolName, string serverId) {
        if (qualifiedToolName is null || serverId.Length == 0 || !qualifiedToolName.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        var rest      = qualifiedToolName[Prefix.Length..];
        var separator = rest.IndexOf(Separator, StringComparison.Ordinal);
        if (separator <= 0) return false;

        var server = rest[..separator];

        return (string.Equals(server, serverId, StringComparison.Ordinal)
             || string.Equals(server, serverId.Replace('-', '_'), StringComparison.Ordinal))
            && Served.Contains(rest[(separator + Separator.Length)..]);
    }
}
