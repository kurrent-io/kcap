using System.Collections.Frozen;

namespace Capacitor.Cli.Core.Mcp;

/// <summary>The groups kcap's MCP tools come in. Every tool belongs to one, and any of them can share a process.</summary>
public static class KcapMcpToolsets {
    /// <summary>In the order tools and instructions are sent in.</summary>
    public static readonly IReadOnlyList<string> Names = [
        "workitems", "plans", "sessions", "review", "handoff", "analytics", "memory", "knowledge", "pages", "sharing", "pass", "flows",
    ];

    /// <summary>Those safe to run without a per-call prompt: every tool either reads, or writes kcap's own record of the
    /// work (sessions, plans, work items), the destination the hooks already post to unprompted. That record is shared, so a
    /// write like closing a loose end reaches past this session and rests on the server's own refusals. flows launches a paid
    /// hosted agent; memory, pages, sharing, knowledge and pass can change shared content or its audience, so they rely on
    /// each tool's annotations instead: a harness that reads them still runs the reads unprompted.</summary>
    public static readonly FrozenSet<string> AutoApproved = ["workitems", "plans", "sessions", "review", "handoff", "analytics"];
}
