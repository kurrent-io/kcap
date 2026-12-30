namespace Capacitor.Telemetry.Catalog;

/// <summary>The tools each kcap MCP server declares, which bound what <c>mcp_tools_daily</c> may report.
/// The servers live outside Core, so a test pins this against their own tool lists.</summary>
public static class McpServerTools {
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> ByServer = new Dictionary<string, IReadOnlyList<string>> {
        ["kcap-sessions"] = [
            "get_connection", "get_declared_plans", "get_eval_report", "get_session_evals", "get_session_summary",
            "get_session_transcript", "get_turn", "list_eval_runs", "list_repo_plans", "list_repo_sessions",
            "list_turns", "search_sessions",
        ],
        ["kcap-judge"] = [
            "get_session_errors", "get_session_recap", "get_session_summary", "get_tool_result", "get_transcript",
            "list_authorizations", "list_calls", "list_sources", "list_turns", "open_page", "read_body",
            "read_events", "search_session", "summarize_calls",
        ],
        ["kcap-flow-result"] = [
            "send_flow_message", "submit_review_result",
        ],
        ["kcap-pass"] = [
            "approve_pass", "catch_me_up", "find_colleague", "message", "pass", "pass_status", "what_else",
        ],
        ["kcap-flows"] = [
            "cancel_wakeup", "close_flow", "close_review_flow", "get_flow_definition", "get_flow_status",
            "get_review_flow_status", "list_flow_definitions", "list_reviewer_vendors", "list_start_agent_options",
            "list_wakeups", "schedule_wakeup", "send_to_participant", "start_agent", "start_flow",
            "start_review_flow", "submit_review_round",
        ],
        ["kcap-memory"] = [
            "append_memory_entry", "archive_memory", "get_memory", "list_memory_entries", "reopen_memory_entry",
            "rescope_memory", "save_memory", "search_memories", "settle_memory_entry", "update_memory",
        ],
        ["kcap-workitems"] = [
            "cancel_work_item_eval", "claim_loose_end", "close_loose_end", "declare_loose_end",
            "declare_work_breakdown", "declare_work_incomplete", "declare_work_item", "declare_work_relation",
            "detach_work_item", "dismiss_next_work", "get_next_work", "get_session_work_items",
            "get_work_item_eval", "get_work_item_topology", "list_dismissed_next_work", "list_loose_ends",
            "list_work_item_evals", "merge_work_item", "release_loose_end", "reopen_loose_end",
            "request_work_item_eval", "restore_next_work", "retract_work_breakdown", "retract_work_relation",
        ],
        ["kcap-plans"] = [
            "declare_plan_document", "get_plan", "set_plan_tasks", "update_plan_task",
        ],
        ["kcap-handoff"] = [
            "continue_session",
        ],
        ["kcap-analytics"] = [
            "get_analytics_schema", "query_analytics",
        ],
        ["kcap-pages"] = [
            "await_page_responses", "close_page_responses", "get_page", "get_page_guide", "get_page_results",
            "list_my_pages", "publish_page", "search_pages",
        ],
        ["kcap-comments"] = [
            "delete_comment", "list_comments", "mark_comment_fixed", "post_comment",
        ],
        ["kcap-sharing"] = [
            "list_sharing_grants", "remove_sharing_grant", "search_sharing_candidates", "set_sharing_grant",
        ],
        ["kcap-knowledge"] = [
            "adjust_skill_members", "curate_fact_cluster", "edit_skill_body", "get_skill", "list_facts",
            "list_skills", "search_facts", "transition_skill",
        ],
        ["kcap-review"] = [
            "get_file_context", "get_pr_summary", "get_transcript", "list_pr_files", "list_sessions",
            "search_context",
        ],
    };

    public static IReadOnlyList<string> Servers { get; } = [.. ByServer.Keys];

    public static IReadOnlyList<string> Tools { get; } = [.. ByServer.Values.SelectMany(t => t).Distinct().Order(StringComparer.Ordinal)];
}
