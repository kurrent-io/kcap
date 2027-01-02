namespace Capacitor.Cli.Core.Mcp;

/// <summary>One kcap MCP server, described semantically (no harness field names). <paramref name="ToolTimeout"/> is how long
/// one of the server's tool calls may block; a harness with a per-server tool timeout has it written into the registration,
/// so the harness never aborts a call the server itself bounds.</summary>
public sealed record KcapMcpServer(string Name, string[] Args, bool NeedsProjectCwd, string? Description, TimeSpan? ToolTimeout = null) {
    /// <summary>The <see cref="KcapMcpToolsets"/> it serves.</summary>
    public IReadOnlyList<string> Toolsets => KcapMcpServers.ToolsetsIn(Args);

    /// <summary>The server without the toolsets another entry has.</summary>
    public KcapMcpServer Without(IReadOnlySet<string> others) => Args is ["mcp", ToolsetsArg, _, .. var rest] && Toolsets.Any(others.Contains)
        ? this with { Args = ["mcp", ToolsetsArg, string.Join(',', Toolsets.Where(t => !others.Contains(t))), .. rest] }
        : this;

    /// <summary>Whether these arguments start it, with all its toolsets or with the ones no other entry has.</summary>
    public bool IsStartedBy(IReadOnlyList<string> args) {
        var given = KcapMcpServers.ToolsetsIn(args);

        return given.Count > 0 && args.SequenceEqual(Without(Toolsets.Except(given).ToHashSet()).Args);
    }

    const string ToolsetsArg = "--toolsets";

    /// <summary>Whether the harness's per-server trust knob, where it has one (see <see cref="McpConfigShape.Trust"/>), is set.
    /// The knob covers every tool of the server, so it takes every toolset being one of <see cref="KcapMcpToolsets.AutoApproved"/>.</summary>
    public bool AutoApprove => Toolsets is { Count: > 0 } toolsets && toolsets.All(KcapMcpToolsets.AutoApproved.Contains);
}

/// <summary>The single source of truth for the kcap MCP servers. Every writer
/// (Codex TOML, the JSON harnesses, the bundled `.mcp.json`) derives from this.</summary>
public static class KcapMcpServers {
    public const string Command = "kcap";

    /// <summary>The toolsets a server started with these arguments has, empty when they are no kcap server's.</summary>
    public static IReadOnlyList<string> ToolsetsIn(IReadOnlyList<string> args) => args switch {
        ["mcp", "--toolsets", var names, ..] => names.Split(',', StringSplitOptions.RemoveEmptyEntries),
        ["mcp", "artefacts", ..]             => ["pages"],
        ["mcp", var alone, ..]               => [alone],
        _                                    => [],
    };

    /// <summary>The vendor a flows registration is stamped with, null for one that is not.</summary>
    internal static string? DriverOf(KcapMcpServer s) => s.Args is [.., DriverArg, var driver] ? driver : null;

    /// <summary>Whether a server's name says it serves toolsets. What follows <c>kcap</c> is a label: a server's command says
    /// which toolsets it has, and a call's tool which one it is for. The two servers left out have tools that share a name
    /// with a toolset's.</summary>
    public static bool HasToolsets(string server) =>
        server is "kcap" or ['k', 'c', 'a', 'p', '-' or '_', ..] && server.Replace('_', '-') is not ("kcap-judge" or KcapMcpRegistry.ReservedResultChannelId);

    /// <summary>The one server whose registration carries a driver stamp (see <see cref="ForHarness"/>).</summary>
    internal const string FlowsServerName = "kcap-flows";

    /// <summary>The flag that stamps the driving harness's vendor into the flows registration.</summary>
    internal const string DriverArg = "--driver";

    /// <summary>A server needs its tools to have one trust level, because Codex and Gemini take trust for a whole server. Flows
    /// has its own so that it can be left out as a whole: it starts paid agents, and a flow must not start flows.</summary>
    public static readonly IReadOnlyList<KcapMcpServer> All = [
        new("kcap-work", ["mcp", "--toolsets", "workitems,plans,sessions,review,handoff,analytics"], NeedsProjectCwd: true,
            "Everything kcap keeps about the work: kcap work items (find, start and publish work), kcap plans (declare a plan and its tasks, and read them back after compaction), kcap sessions (search past sessions for the reasoning behind prior work before git log or grep), kcap PR review (why a PR was written the way it was), kcap handoff (continue a session whose agent is gone) and kcap analytics (read-only SQL over coding-agent usage and cost). Repo-aware: defaults to the current repo."),
        new("kcap-knowledge", ["mcp", "--toolsets", "memory,knowledge"], NeedsProjectCwd: true,
            "What the team knows, kept in kcap: kcap memory (search, read and save durable learnings) and kcap knowledge (read retained facts and curated skills; fine-tune skills by editing drafts, changing lifecycle or membership, and curating facts). Repo-aware: defaults to the current repo."),
        // A send and the follow-up it declares each have a 100-second budget, past some harnesses' default tool timeout.
        new("kcap-sharing", ["mcp", "--toolsets", "pages,sharing,pass"], NeedsProjectCwd: true,
            "Show and hand work to people through kcap: kcap pages (publish a self-contained HTML page — a plan, a report, a comparison, the artifact the user asked for — and get back a link), kcap sharing (who can open what kcap shares, such as a page, one grant at a time) and kcap pass (pass a work item, session, page or hosted agent to a colleague with a brief, message them, and catch up on passes colleagues sent). A page has no network access, so everything is inlined, and it is private until you share it. Offers no kcap pass tools where the server does not offer passes.",
            ToolTimeout: TimeSpan.FromMinutes(10)),
        // A start or round call holds the tool call open while the reviewer works, bounded by the
        // flows server at under 5 minutes; the registration's timeout sits well above that bound.
        new(FlowsServerName, ["mcp", "--toolsets", "flows"], NeedsProjectCwd: true,
            "kcap flows: structured AI agent flows, and start_agent to hand a task to a SEPARATE hosted agent that runs on its own; requires login + a running daemon.",
            ToolTimeout: TimeSpan.FromMinutes(10)),
    ];

    /// <summary>Server names an existing harness config may still carry. Registration and uninstall remove
    /// an entry kcap owns under one of these; an entry the user changed is left alone.</summary>
    public static readonly IReadOnlyList<string> Retired = [.. KcapMcpReplacements.ByOldName.Keys];

    /// <summary>Codex receives every canonical server. Flows is never auto-approved.</summary>
    public static IReadOnlyList<KcapMcpServer> ForCodex => All;

    /// <summary>The bare set for JSON harnesses; <see cref="ForHarness"/> stamps flows with
    /// the driving vendor when a harness registers it.</summary>
    public static IReadOnlyList<KcapMcpServer> ForCursor => All;

    /// <summary>The server set one JSON harness registers, with its <c>kcap-flows</c> entry stamped
    /// <c>--driver &lt;vendor&gt;</c>. The stamp is the ONLY per-process signal for the driving harness's
    /// identity on the six JSON harnesses, which — unlike Claude Code and Codex — export no distinctive
    /// env var into the long-lived MCP server child (see <c>DriverVendor</c> / <c>HarnessRequesterContext</c>).
    /// The extra argv reaches the SAME toolset and therefore the same tool
    /// schema; it only tells the server which vendor is driving, so a reviewer can be recommended that
    /// differs from it. Claude/Codex stay on env inference (unstamped), so their registrations are
    /// unchanged.</summary>
    public static IReadOnlyList<KcapMcpServer> ForHarness(string vendor) =>
        [.. ForCursor.Select(s => s.Name == FlowsServerName
            ? s with { Args = [.. s.Args, DriverArg, vendor] }
            : s)];
}
