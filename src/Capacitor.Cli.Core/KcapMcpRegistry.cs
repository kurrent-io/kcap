using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core;

/// <summary> D-c: the kcap-owned MCP server registry — the ONLY source a flow
/// definition's mcp: allowlist resolves against (never user config). StartsFlows marks
/// servers that can start flows; they are stripped from every allowlist regardless of
/// listing (the recursion guard — the server strips too, this is the authoritative layer).
/// Ids are canonical lower-case; names resolve case-insensitively so casing can't dodge the strip.</summary>
/// <param name="Id">The server it is registered as; several allowlist names can lead to one.</param>
public sealed record KcapMcpServerDescriptor(string Id, string[] Args, bool StartsFlows);

/// <summary>One tool served by the reserved result channel
/// (<see cref="KcapMcpRegistry.ReservedResultChannelId"/>). <paramref name="UnattendedSafe"/> marks
/// it auto-approvable for ANY unattended flow participant: today's two tools only POST to the
/// participant's own flow run on the server — they read nothing and mutate nothing else. The POST
/// rides the daemon user's normally-authenticated HTTP client; the <c>agent_id</c> in the body is
/// request correlation, NOT authentication — the server authorizes the authenticated principal
/// against the exact active agent assignment and derives flow/source identity from it, rejecting
/// closed or mismatched assignments. Participant→driver notes are an intentional
/// prompt-injection-shaped channel across the driver↔participant trust boundary; the driver-side
/// tooling treats them as untrusted text.</summary>
public sealed record ReservedResultChannelTool(string Name, bool UnattendedSafe);

public static class KcapMcpRegistry {
    /// <summary>The server a flow participant gets read-only, whatever name asked for it.</summary>
    const string WorkServer = "kcap-work";

    const string ReadOnlyOption = "--read-only";

    /// <summary>Every name an allowlist may hold: today's servers, and those stored definitions still name.</summary>
    public static IEnumerable<string> AllNames => KcapMcpServers.All.Select(s => s.Name).Concat(KcapMcpReplacements.ByOldName.Keys);

    /// <summary>What one allowlist name launches, null for a name that is no server. Case-insensitive, trims
    /// surrounding whitespace, and takes the null a wire-deserialized allowlist can hold.</summary>
    public static KcapMcpServerDescriptor? Resolve(string? name) => ResolveAll([name], out _) is [var only] ? only : null;

    /// <summary>The servers an allowlist launches, one for all the names that lead to it. A name gives the toolset it had as
    /// a server of its own and not the rest of the server it is on now, so a stored definition gains no tool that
    /// writes; the work server comes whole, and read-only.</summary>
    /// <param name="unknown">The names that are no server, in the order given.</param>
    public static IReadOnlyList<KcapMcpServerDescriptor> ResolveAll(IEnumerable<string?> allowlist, out IReadOnlyList<string> unknown) {
        var toolsets = new Dictionary<string, HashSet<string>>();
        var order    = new List<string>();
        var rejected = new List<string>();

        foreach (var name in allowlist) {
            if (Find(name?.Trim()) is not var (server, own)) {
                rejected.Add(name ?? "(null)");
                continue;
            }

            if (!toolsets.TryGetValue(server, out var given)) {
                toolsets[server] = given = [];
                order.Add(server);
            }
            given.UnionWith(own);
        }

        unknown = rejected;

        return [.. order.Select(server => Descriptor(server, KcapMcpToolsets.Names.Where(toolsets[server].Contains)))];
    }

    static KcapMcpServerDescriptor Descriptor(string server, IEnumerable<string> toolsets) {
        string[] args = ["mcp", "--toolsets", string.Join(',', toolsets)];

        return new(server, server == WorkServer ? [.. args, ReadOnlyOption] : args, StartsFlows: server == KcapMcpServers.FlowsServerName);
    }

    static (string Server, IReadOnlyList<string> Toolsets)? Find(string? name) {
        if (string.IsNullOrEmpty(name)) return null;

        name = name.ToLowerInvariant();
        var server = KcapMcpServers.All.FirstOrDefault(s => s.Name == KcapMcpReplacements.ByOldName.GetValueOrDefault(name, name));
        if (server is null) return null;

        return server.Name == WorkServer ? (server.Name, server.Toolsets)
            : (server.Name, [name == "kcap-artefacts" ? "pages" : name["kcap-".Length..]]);
    }

    // ── Unattended review-flow reviewer auto-approval ──────────────────────────────────
    //
    // A hosted review-flow reviewer runs unattended, so any MCP tool it calls must be auto-approved
    // (no human to prompt). Authorization is a per-reviewer bridge token (see LocalPermissionBridge);
    // this registry defines which servers may be covered, restricted to the one launched READ-ONLY. A bare Codex tool
    // name carries no server, so it must be one of ReviewFlowUnattendedSafeTools: a Codex sandbox
    // escalation arrives bare too.

    /// <summary>The read-only kcap servers a review-flow reviewer may auto-approve. A flow
    /// allowlist containing anything else fails the launch fast (never a silent auto-approve or a
    /// hang). Case-insensitive.</summary>
    public static readonly IReadOnlySet<string> ReviewFlowAutoApprovableServers =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { WorkServer };

    /// <summary>The reserved result-submission server every review-flow reviewer is launched with,
    /// injected by the launcher independent of the allowlist. It is intentionally NOT a registry
    /// entry, so <see cref="TryResolveReviewFlowAllowlist"/> treats it as an already-satisfied no-op
    /// (never a rejection, never re-emitted) — the server's dynamic-flow policy legitimately lists
    /// it, and every reviewer runtime must agree on that.</summary>
    public const string ReservedResultChannelId = "kcap-flow-result";

    /// <summary>The server a borrowed-snapshot review is injected with, independent of the allowlist, and
    /// the one tool it serves. Read-only, so every unattended reviewer may auto-approve it.</summary>
    public const string ReviewContextServerId = "kcap-review-context";
    public const string ReviewContextTool     = "get_branch_authored_mcp_configs";

    /// <summary>Whether <paramref name="name"/> names the reserved result channel (case-insensitive).</summary>
    public static bool IsReservedResultChannel(string name) =>
        string.Equals(name, ReservedResultChannelId, StringComparison.OrdinalIgnoreCase);

    /// <summary>How long a harness with a per-server tool timeout lets one result-channel call run.
    /// It must exceed the channel's own delivery deadline, or the harness abandons a submit that is
    /// still riding out a server restart.</summary>
    public static readonly TimeSpan ReservedResultChannelToolTimeout = TimeSpan.FromSeconds(300);

    /// <summary>The ordered catalog of every tool the reserved result channel serves — the single
    /// source of truth. <c>McpFlowResultServer</c>'s <c>tools/list</c>, Copilot's ACP
    /// <c>--available-tools</c> argv, and <c>LocalPermissionBridge</c>'s unattended auto-approve are
    /// all contract-tested against it, so the next tool addition can't silently regress one of the
    /// three. Order is the advertised order (<c>submit_review_result</c> first) and is load-bearing:
    /// the ACP argv assertions are byte-exact.</summary>
    public static readonly IReadOnlyList<ReservedResultChannelTool> ReservedResultChannelTools = [
        new("submit_review_result", UnattendedSafe: true),
        new("send_flow_message",    UnattendedSafe: true),
    ];

    /// <summary>Membership view of <see cref="ReservedResultChannelTools"/>' unattended-safe names.
    /// Ordinal (case-sensitive): this set feeds a permission auto-approve, so a case variant of a
    /// safe name is NOT the safe name.</summary>
    public static readonly IReadOnlySet<string> ReservedResultChannelUnattendedSafeTools =
        ReservedResultChannelTools.Where(t => t.UnattendedSafe)
                                  .Select(t => t.Name)
                                  .ToHashSet(StringComparer.Ordinal);

    /// <summary>The tools of the review toolset. An attended PR review is launched with a server of these alone beside the
    /// person's own, and may use them without asking.</summary>
    public static readonly IReadOnlySet<string> PrReviewTools = new HashSet<string>(StringComparer.Ordinal) {
        "get_pr_summary", "list_pr_files", "get_pr_file_context", "search_pr_context", "list_pr_sessions", "get_pr_transcript",
    };

    /// <summary>Explicit, reviewed classification: each auto-approvable server → the exact tool
    /// names it offers a reviewer. The single source of
    /// truth the contract guard test cross-checks against what the server lists with <c>--read-only</c>;
    /// a new read-only tool trips that guard until it's classified here
    /// in a reviewed change.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ReviewFlowUnattendedSafeTools =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase) {
            [WorkServer] = new HashSet<string>(PrReviewTools, StringComparer.Ordinal) {
                "search_sessions", "list_repo_sessions", "get_session_summary", "get_session_transcript",
                "get_turn", "list_turns", "list_repo_plans", "get_declared_plans", "get_session_evals",
                "get_eval_report", "list_eval_runs", "get_connection",
                "list_session_work", "list_work", "list_dismissed_next_work", "list_loose_ends",
                "list_work_item_evals", "get_work_item_eval",
                "get_plan", "get_analytics_schema", "query_analytics",
            },
        };

    /// <summary>Resolve a review-flow reviewer allowlist to canonical, auto-approvable server ids.
    /// Returns <c>true</c> + the deduped canonical ids only when EVERY entry resolves to a
    /// <see cref="ReviewFlowAutoApprovableServers"/> member; returns <c>false</c> + the offending
    /// <paramref name="rejected"/> name when any entry is unknown, flow-starting, or not
    /// auto-approvable (the caller fails the launch — never silently drops it). A null/empty input
    /// is valid (<c>true</c> + empty): such a reviewer only uses the separately-injected
    /// <c>kcap-flow-result</c> submit channel.</summary>
    public static bool TryResolveReviewFlowAllowlist(IReadOnlyList<string>? names, out string[] servers, out string? rejected) {
        rejected = null;

        if (names is null || names.Count == 0) {
            servers = [];

            return true;
        }

        var result = new List<string>();
        var seen   = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names) {
            // The reserved result channel is always injected by the launcher, so it is a no-op here
            // (satisfied, never re-emitted, never rejected) — consistent across every reviewer runtime.
            if (string.Equals(name?.Trim(), ReservedResultChannelId, StringComparison.OrdinalIgnoreCase))
                continue;

            var d = Resolve(name);

            if (d is null || d.StartsFlows || !ReviewFlowAutoApprovableServers.Contains(d.Id)) {
                rejected = name?.Trim();
                servers  = [];

                return false;
            }

            if (seen.Add(d.Id)) result.Add(d.Id);
        }

        servers = [.. result];

        return true;
    }
}
