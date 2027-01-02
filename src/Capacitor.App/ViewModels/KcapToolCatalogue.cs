using System.Collections.Frozen;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.App.ViewModels;

/// The kcap MCP tools in the product's words. Matching is by bare tool name: Claude prefixes the
/// server (`mcp__plugin_kcap_kcap-plans__x`), Codex records `x` alone. A prefixed name must name a
/// kcap server, so another vendor's `save_memory` is not ours.
public static class KcapToolCatalogue {
    const string McpPrefix = "mcp__";
    const string KcapPlugin = "plugin_kcap_";
    const string Separator = "__";
    const string PiPrefix = "kcap_";
    const string SelectPrefix = "select:";

    internal static readonly KcapToolEntry[] Entries = [
        // pages
        new("publish_page",              ToolCategory.Artefact, "Published page",           "title",  ToolCardKind.Page),
        new("await_page_responses",      ToolCategory.Artefact, "Waiting for answers",      null),
        new("get_page_results",          ToolCategory.Artefact, "Read answers",             null),
        new("close_page_responses",      ToolCategory.Artefact, "Closed answers",           null),
        new("list_my_pages",             ToolCategory.Artefact, "Listed pages",             null),
        new("search_pages",              ToolCategory.Artefact, "Searched pages",           "query"),
        new("get_page",                  ToolCategory.Artefact, "Read page",                null),
        new("get_page_guide",            ToolCategory.Artefact, "Read the page guide",      null),
        // tools recorded transcripts still carry: set_page_visibility, and the page tools under their artefact names
        new("set_page_visibility",       ToolCategory.Artefact, "Shared page",              "visibility"),
        new("publish_artefact",          ToolCategory.Artefact, "Published page",           "title",  ToolCardKind.Page),
        new("set_artefact_visibility",   ToolCategory.Artefact, "Shared page",              "visibility"),
        new("await_artefact_responses",  ToolCategory.Artefact, "Waiting for answers",      null),
        new("get_artefact_results",      ToolCategory.Artefact, "Read answers",             null),
        new("close_artefact_responses",  ToolCategory.Artefact, "Closed answers",           null),
        new("list_my_artefacts",         ToolCategory.Artefact, "Listed pages",             null),
        // sharing
        new("list_sharing_grants",       ToolCategory.Sharing,  "Listed sharing grants",    null),
        new("search_sharing_candidates", ToolCategory.Sharing,  "Searched sharing candidates", "query"),
        new("set_sharing_grant",         ToolCategory.Sharing,  "Set a sharing grant",      "relation"),
        new("remove_sharing_grant",      ToolCategory.Sharing,  "Removed a sharing grant",  null),
        // plans
        new("declare_plan_document",     ToolCategory.Plan,     "Declared document",        "path",   ToolCardKind.Document),
        new("set_plan_tasks",            ToolCategory.Plan,     "Set plan tasks",           null),
        new("update_plan_task",          ToolCategory.Plan,     "Updated task",             "status"),
        new("get_plan",                  ToolCategory.Plan,     "Read the plan",            null),
        // work items
        new("create_work_item",          ToolCategory.Work,     "Created a work item",      "title"),
        new("write_part",                ToolCategory.Work,     "Wrote a part",             "title"),
        new("list_session_work",         ToolCategory.Work,     "Listed session work",      null),
        new("list_work",                 ToolCategory.Work,     "Listed work",              null),
        new("start_work",                ToolCategory.Work,     "Started work",             null),
        new("publish_work",              ToolCategory.Work,     "Published a result",       null),
        new("leave_work",                ToolCategory.Work,     "Left work",                null),
        new("declare_work_item",         ToolCategory.Work,     "Attached work item",       "issue_key"),
        new("declare_loose_end",         ToolCategory.Work,     "Left a loose end",         "title"),
        new("close_loose_end",           ToolCategory.Work,     "Closed a loose end",       null),
        new("get_next_work",             ToolCategory.Work,     "Checked what to do next",  null),
        new("declare_work_breakdown",    ToolCategory.Work,     "Declared work breakdown",  null),
        new("declare_work_relation",     ToolCategory.Work,     "Declared work relation",   null),
        new("merge_work_item",           ToolCategory.Work,     "Merged work items",        null),
        new("create_work_item_part",     ToolCategory.Work,     "Created a part",           "title"),
        new("add_work_item_link",        ToolCategory.Work,     "Added a link",             "reference"),
        new("wait_on_part",              ToolCategory.Work,     "Said a part waits",        null),
        new("stop_waiting_on_part",      ToolCategory.Work,     "Stopped a part waiting",   null),
        new("get_work_item_parts",       ToolCategory.Work,     "Read parts",               null),
        new("detach_work_item",          ToolCategory.Work,     "Detached work item",       null),
        new("declare_work_incomplete",   ToolCategory.Work,     "Declared work incomplete", null),
        new("dismiss_next_work",         ToolCategory.Work,     "Dismissed a suggestion",   null),
        new("get_session_work_items",    ToolCategory.Work,     "Read work items",          null),
        new("request_work_item_eval",    ToolCategory.Work,     "Requested an evaluation",  null),
        // memory and knowledge
        new("save_memory",               ToolCategory.Memory,   "Saved memory",             "slug"),
        new("search_memories",           ToolCategory.Memory,   "Searched memory",          "query"),
        new("get_memory",                ToolCategory.Memory,   "Read memory",              "slug"),
        new("update_memory",             ToolCategory.Memory,   "Updated memory",           "slug"),
        new("archive_memory",            ToolCategory.Memory,   "Archived memory",          "slug"),
        new("search_facts",              ToolCategory.Memory,   "Searched facts",           "query"),
        new("list_facts",                ToolCategory.Memory,   "Listed facts",             null),
        new("get_skill",                 ToolCategory.Memory,   "Read skill",               "slug"),
        new("list_skills",               ToolCategory.Memory,   "Listed skills",            null),
        // sessions, handoff, analytics, review
        new("search_sessions",           ToolCategory.Session,  "Searched sessions",        "query"),
        new("get_session_transcript",    ToolCategory.Session,  "Read session",             "session_id"),
        new("get_session_summary",       ToolCategory.Session,  "Read session summary",     "session_id"),
        new("list_repo_sessions",        ToolCategory.Session,  "Listed sessions",          null),
        new("get_declared_plans",        ToolCategory.Session,  "Read declared plans",      null),
        new("list_repo_plans",           ToolCategory.Session,  "Listed plans",             null),
        new("get_turn",                  ToolCategory.Session,  "Read a turn",              null),
        new("list_turns",                ToolCategory.Session,  "Listed turns",             null),
        new("continue_session",          ToolCategory.Session,  "Continued session",        "session_id"),
        new("query_analytics",           ToolCategory.Session,  "Ran analytics query",      "sql"),
        new("get_analytics_schema",      ToolCategory.Session,  "Read analytics schema",    null),
        new("get_pr_summary",            ToolCategory.Session,  "Read PR summary",          null),
        new("list_pr_files",             ToolCategory.Session,  "Listed PR files",          null),
        new("list_pr_sessions",          ToolCategory.Session,  "Listed PR sessions",       null),
        new("search_pr_context",         ToolCategory.Session,  "Searched session context", "query"),
        new("get_pr_file_context",       ToolCategory.Session,  "Read file context",        "path"),
        new("get_pr_transcript",         ToolCategory.Session,  "Read transcript",          null),
        // the names recorded transcripts still carry for three of these; `list_sessions` is too common to claim by bare name
        new("search_context",            ToolCategory.Session,  "Searched session context", "query"),
        new("get_file_context",          ToolCategory.Session,  "Read file context",        "path"),
        new("get_transcript",            ToolCategory.Session,  "Read transcript",          null),
        // flows and hosted agents
        new("start_review_flow",         ToolCategory.Flow,     "Started review flow",      "kind",   ToolCardKind.Flow),
        new("start_flow",                ToolCategory.Flow,     "Started flow",             "definition_id", ToolCardKind.Flow),
        new("start_agent",               ToolCategory.Flow,     "Started hosted agent",     "prompt", ToolCardKind.Agent),
        new("submit_review_round",       ToolCategory.Flow,     "Submitted review round",   null),
        new("get_review_flow_status",    ToolCategory.Flow,     "Checked flow status",      null),
        new("get_flow_status",           ToolCategory.Flow,     "Checked flow status",      null),
        new("close_review_flow",         ToolCategory.Flow,     "Closed flow",              null),
        new("close_flow",                ToolCategory.Flow,     "Closed flow",              null),
        new("send_to_participant",       ToolCategory.Flow,     "Sent to participant",      null),
        new("list_flow_definitions",     ToolCategory.Flow,     "Listed flow options",      null),
        new("list_reviewer_vendors",     ToolCategory.Flow,     "Listed flow options",      null),
        new("list_start_agent_options",  ToolCategory.Flow,     "Listed flow options",      null),
        new("schedule_wakeup",           ToolCategory.Flow,     "Scheduled wake-up",        "prompt"),
        new("list_wakeups",              ToolCategory.Flow,     "Listed wake-ups",          null),
        new("cancel_wakeup",             ToolCategory.Flow,     "Cancelled wake-up",        null),
        // passes; recorded transcripts also carry `pass` and `message`, too common to claim by bare name
        new("find_colleague",            ToolCategory.Work,     "Found colleague",          "name"),
        new("pass_to_colleague",         ToolCategory.Work,     "Passed to a colleague",    null),
        new("message_colleague",         ToolCategory.Work,     "Messaged a colleague",     null),
        new("pass_status",               ToolCategory.Work,     "Checked a pass",           null),
        new("catch_me_up",               ToolCategory.Work,     "Caught up on passes",      null),
        new("get_pass_details",          ToolCategory.Work,     "Asked what else to know",  null),
        new("what_else",                 ToolCategory.Work,     "Asked what else to know",  null),
    ];

    static readonly FrozenDictionary<string, KcapToolEntry> ByTool =
        Entries.ToFrozenDictionary(e => e.Tool, StringComparer.Ordinal);

    /// Category per toolset, by the server name a recording gives it on its own, for a kcap tool the table does not list.
    /// A recording can hold tools no toolset has any more, and there the server is all there is to go by.
    static readonly FrozenDictionary<string, ToolCategory> ServerCategories = new Dictionary<string, ToolCategory>(StringComparer.Ordinal) {
        ["kcap-pages"]     = ToolCategory.Artefact,
        ["kcap-artefacts"] = ToolCategory.Artefact,
        ["kcap-sharing"]   = ToolCategory.Sharing,
        ["kcap-plans"]     = ToolCategory.Plan,
        ["kcap-workitems"] = ToolCategory.Work,
        ["kcap-memory"]    = ToolCategory.Memory,
        ["kcap-knowledge"] = ToolCategory.Memory,
        ["kcap-sessions"]  = ToolCategory.Session,
        ["kcap-handoff"]   = ToolCategory.Session,
        ["kcap-analytics"] = ToolCategory.Session,
        ["kcap-review"]    = ToolCategory.Session,
        ["kcap-flows"]     = ToolCategory.Flow,
        ["kcap-pass"]      = ToolCategory.Work,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// The same category by tool, for a server that has several toolsets. Not table entries, because a bare name there is
    /// claimed as kcap's.
    static readonly FrozenDictionary<string, ToolCategory> ToolsetCategories = McpServerTools.ByServer
        .Where(s => ServerCategories.ContainsKey(s.Key))
        .SelectMany(s => s.Value, (s, tool) => (Tool: tool, Category: ServerCategories[s.Key]))
        .ToFrozenDictionary(t => t.Tool, t => t.Category, StringComparer.Ordinal);

    public static KcapToolEntry? Match(string? toolName) {
        if (string.IsNullOrEmpty(toolName)) return null;
        var (server, tool) = Split(toolName);
        if (server is null) return ByTool.GetValueOrDefault(tool);
        if (CategoryOf(server, tool) is not { } category) return null;
        return ByTool.GetValueOrDefault(tool) ?? new KcapToolEntry(tool, category, Humanise(tool), null);
    }

    /// Null unless the call is one of kcap's: a server's name says it is kcap's, and the tool which toolset it is from.
    static ToolCategory? CategoryOf(string server, string tool) {
        if (!KcapMcpServers.HasToolsets(server)) return null;
        if (ToolsetCategories.TryGetValue(tool, out var category)) return category;
        if (ServerCategories.TryGetValue(server, out category)) return category;
        return ByTool.GetValueOrDefault(tool)?.Category;
    }

    /// "Linear · create issue" for a prefixed name from another server; null for anything else.
    public static string? ForeignLabel(string? toolName) {
        if (string.IsNullOrEmpty(toolName)) return null;
        var (server, tool) = Split(toolName);
        if (server is null || server.Length == 0 || tool.Length == 0) return null;
        return $"{Humanise(NormalizeForeignServer(server))} · {tool.Replace('_', ' ')}";
    }

    public static bool IsToolSearch(string? toolName) =>
        string.Equals(toolName, "ToolSearch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(toolName, "tool_search", StringComparison.OrdinalIgnoreCase);

    /// Shortens MCP tool-search queries (`select:mcp__plugin_kcap_...` or space-separated tool
    /// names) to comma-separated bare tool names so the row fits on one scannable line.
    public static string FormatToolSearchQuery(string? query) {
        if (string.IsNullOrWhiteSpace(query)) return "";
        var trimmed = query.Trim();
        var isSelect = trimmed.StartsWith(SelectPrefix, StringComparison.OrdinalIgnoreCase);
        var body = isSelect ? trimmed[SelectPrefix.Length..] : trimmed;
        var parts = body.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        if (!isSelect && !parts.All(IsToolIdentifierToken)) return trimmed;
        var items = new List<(string? Server, string Clean)>(parts.Length);
        var seenRaw = new HashSet<string>(StringComparer.Ordinal);
        var cleanCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in parts) {
            if (!seenRaw.Add(part)) continue;
            var (server, tool) = Split(part);
            var clean = tool.Length > 0 ? tool : part;
            items.Add((server, clean));
            cleanCounts[clean] = cleanCounts.GetValueOrDefault(clean) + 1;
        }
        var names = new List<string>(items.Count);
        foreach (var (server, clean) in items) {
            var formatted = cleanCounts[clean] > 1 && !string.IsNullOrEmpty(server)
                ? $"{Humanise(NormalizeForeignServer(server))} · {clean}"
                : clean;
            names.Add(formatted);
        }
        return string.Join(", ", names);
    }

    static bool IsToolIdentifierToken(string token) =>
        token.Contains('_', StringComparison.Ordinal) || token.StartsWith(McpPrefix, StringComparison.Ordinal);

    // (server, tool) for `mcp__<server>__<tool>` or Pi's `kcap_<server>_<tool>`; (null, name) for a
    // bare name. A plugin server segment (`plugin_linear_linear`) keeps its last `_`-separated token, and
    // one of kcap's own all that follows the plugin, because the server's name can hold a `_` itself.
    static (string? Server, string Tool) Split(string name) {
        if (name.StartsWith(PiPrefix, StringComparison.Ordinal)) {
            var piRest = name[PiPrefix.Length..];
            var underscore = piRest.IndexOf('_');
            if (underscore > 0 && underscore < piRest.Length - 1) {
                var piServer = "kcap-" + piRest[..underscore];
                var piTool   = piRest[(underscore + 1)..];
                if (CategoryOf(piServer, piTool) is not null) return (piServer, piTool);
            }
        }
        if (!name.StartsWith(McpPrefix, StringComparison.Ordinal)) return (null, name);
        var rest = name[McpPrefix.Length..];
        var cut = rest.LastIndexOf(Separator, StringComparison.Ordinal);
        if (cut <= 0) return ("", cut < 0 ? rest : rest[(cut + Separator.Length)..]);
        var server = rest[..cut];
        if (server.StartsWith(KcapPlugin, StringComparison.Ordinal) && KcapMcpServers.HasToolsets(server[KcapPlugin.Length..]))
            server = server[KcapPlugin.Length..];
        else if (server.StartsWith("plugin_", StringComparison.Ordinal)) server = server[(server.LastIndexOf('_') + 1)..];
        return (server, rest[(cut + Separator.Length)..]);
    }

    /// The server word a lone foreign MCP call shows in place of "Tool". Null for a kcap tool or a bare name.
    public static string? ForeignServer(string? toolName) {
        if (string.IsNullOrEmpty(toolName)) return null;
        var (server, tool) = Split(toolName);
        if (string.IsNullOrEmpty(server) || tool.Length == 0 || CategoryOf(server, tool) is not null) return null;
        return Humanise(NormalizeForeignServer(server));
    }

    static string NormalizeForeignServer(string server) {
        const string claudeAi = "claude_ai_";
        return server.StartsWith(claudeAi, StringComparison.Ordinal) && server.Length > claudeAi.Length
            ? server[claudeAi.Length..]
            : server;
    }

    static string Humanise(string token) {
        var words = token.Replace('_', ' ').Replace('-', ' ').Trim();
        return words.Length == 0 ? words : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
