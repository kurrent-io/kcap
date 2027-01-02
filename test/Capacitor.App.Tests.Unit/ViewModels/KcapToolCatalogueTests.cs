using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// Pure: no dispatcher, so no session constraint.
public class KcapToolCatalogueTests {
    [Test]
    [Arguments("mcp__plugin_kcap_kcap-plans__declare_plan_document")]
    [Arguments("mcp__kcap-plans__declare_plan_document")]
    [Arguments("declare_plan_document")]
    public async Task Claude_and_codex_spellings_of_one_tool_match_the_same_entry(string name) {
        var entry = KcapToolCatalogue.Match(name);
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.Tool).IsEqualTo("declare_plan_document");
        await Assert.That(entry.Category).IsEqualTo(ToolCategory.Plan);
        await Assert.That(entry.Card).IsEqualTo(ToolCardKind.Document);
    }

    [Test]
    public async Task Pi_spells_a_kcap_tool_with_its_server_between_underscores() {
        var document = KcapToolCatalogue.Match("kcap_plans_declare_plan_document")!;
        await Assert.That(document.Tool).IsEqualTo("declare_plan_document");
        await Assert.That(document.Card).IsEqualTo(ToolCardKind.Document);

        var work = KcapToolCatalogue.Match("kcap_workitems_declare_work_item")!;
        await Assert.That(work.Category).IsEqualTo(ToolCategory.Work);
        await Assert.That(work.Tool).IsEqualTo("declare_work_item");
    }

    /// A suffix must be the whole bare name: `set_plan_tasks` is not `plan_tasks`, and a foreign
    /// server's `save_memory` is not ours when its server segment says otherwise.
    [Test]
    [Arguments("mcp__other__save_memory")]
    [Arguments("mcp__claude_ai_kcap-plans__some_tool")]
    [Arguments("mcp__claude_ai_kcap-plans__declare_plan_document")]
    [Arguments("mcp__plugin_acme_acme__publish_artefact")]
    [Arguments("mcp__kcapfoo__save_memory")]
    [Arguments("kcap_unknown_no_such_tool")]
    [Arguments("kcap_")]
    [Arguments("kcap_plans")]
    [Arguments("xdeclare_plan_document")]
    [Arguments("Bash")]
    [Arguments("")]
    [Arguments(null)]
    public async Task Names_outside_the_catalogue_do_not_match(string? name) {
        await Assert.That(KcapToolCatalogue.Match(name)).IsNull();
    }

    [Test]
    public async Task Every_entry_has_a_label_and_a_distinct_tool_name() {
        var tools = KcapToolCatalogue.Entries.Select(e => e.Tool).ToList();
        await Assert.That(tools.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(tools.Count);
        foreach (var entry in KcapToolCatalogue.Entries) {
            await Assert.That(entry.Label.Length).IsGreaterThan(0);
            await Assert.That(entry.Tool).IsEqualTo(entry.Tool.ToLowerInvariant());
        }
    }

    [Test]
    [Arguments("publish_artefact", ToolCategory.Artefact, "Published page", "title", ToolCardKind.Page)]
    [Arguments("mcp__plugin_kcap_kcap-pages__publish_page", ToolCategory.Artefact, "Published page", "title", ToolCardKind.Page)]
    [Arguments("kcap_pages_await_page_responses", ToolCategory.Artefact, "Waiting for answers", null, ToolCardKind.None)]
    [Arguments("declare_work_item", ToolCategory.Work, "Attached work item", "issue_key", ToolCardKind.None)]
    [Arguments("save_memory", ToolCategory.Memory, "Saved memory", "slug", ToolCardKind.None)]
    [Arguments("search_sessions", ToolCategory.Session, "Searched sessions", "query", ToolCardKind.None)]
    [Arguments("mcp__plugin_kcap_kcap-pages__search_pages", ToolCategory.Artefact, "Searched pages", "query", ToolCardKind.None)]
    [Arguments("start_agent", ToolCategory.Flow, "Started hosted agent", "prompt", ToolCardKind.Agent)]
    [Arguments("start_review_flow", ToolCategory.Flow, "Started review flow", "kind", ToolCardKind.Flow)]
    [Arguments("await_artefact_responses", ToolCategory.Artefact, "Waiting for answers", null, ToolCardKind.None)]
    [Arguments("schedule_wakeup", ToolCategory.Flow, "Scheduled wake-up", "prompt", ToolCardKind.None)]
    [Arguments("mcp__plugin_kcap_kcap-flows__list_wakeups", ToolCategory.Flow, "Listed wake-ups", null, ToolCardKind.None)]
    [Arguments("cancel_wakeup", ToolCategory.Flow, "Cancelled wake-up", null, ToolCardKind.None)]
    [Arguments("mcp__plugin_kcap_kcap-sharing__set_sharing_grant", ToolCategory.Sharing, "Set a sharing grant", "relation", ToolCardKind.None)]
    [Arguments("get_transcript", ToolCategory.Session, "Read transcript", null, ToolCardKind.None)]
    [Arguments("get_pr_transcript", ToolCategory.Session, "Read transcript", null, ToolCardKind.None)]
    [Arguments("search_pr_context", ToolCategory.Session, "Searched session context", "query", ToolCardKind.None)]
    [Arguments("pass_to_colleague", ToolCategory.Work, "Passed to a colleague", null, ToolCardKind.None)]
    [Arguments("message_colleague", ToolCategory.Work, "Messaged a colleague", null, ToolCardKind.None)]
    [Arguments("what_else", ToolCategory.Work, "Asked what else to know", null, ToolCardKind.None)]
    [Arguments("get_pass_details", ToolCategory.Work, "Asked what else to know", null, ToolCardKind.None)]
    public async Task Entries_carry_category_label_detail_key_and_card_kind(string tool, ToolCategory category, string label, string? detailKey, ToolCardKind card) {
        var entry = KcapToolCatalogue.Match(tool)!;
        await Assert.That(entry.Category).IsEqualTo(category);
        await Assert.That(entry.Label).IsEqualTo(label);
        await Assert.That(entry.DetailKey).IsEqualTo(detailKey);
        await Assert.That(entry.Card).IsEqualTo(card);
    }

    /// A recording can hold any server name kcap or the user gave, and the row must not depend on which.
    [Test]
    [Arguments("kcap")]
    [Arguments("kcap-work")]
    [Arguments("kcap-knowledge")]
    [Arguments("kcap-sharing")]
    [Arguments("kcap_work")]
    public async Task A_tool_reads_the_same_on_any_kcap_server(string server) {
        foreach (var toolset in KcapMcpToolsets.Names)
        foreach (var tool in McpServerTools.ByServer[$"kcap-{toolset}"]) {
            var own = KcapToolCatalogue.Match($"mcp__plugin_kcap_kcap-{toolset}__{tool}");
            await Assert.That(own).IsNotNull();
            await Assert.That(KcapToolCatalogue.Match($"mcp__plugin_kcap_{server}__{tool}")).IsEqualTo(own).Because($"{tool} of {toolset}");
            await Assert.That(KcapToolCatalogue.ForeignServer($"mcp__plugin_kcap_{server}__{tool}")).IsNull();
        }
        await Assert.That(KcapToolCatalogue.Match("kcap_work_update_plan_task")).IsEqualTo(KcapToolCatalogue.Match("kcap_plans_update_plan_task"));
    }

    [Test]
    [Arguments("kcap-pages", "retired_tool", ToolCategory.Artefact)]
    [Arguments("kcap-artefacts", "retired_tool", ToolCategory.Artefact)]
    [Arguments("kcap-artefacts", "publish_artefact", ToolCategory.Artefact)]
    [Arguments("kcap-sharing", "retired_tool", ToolCategory.Sharing)]
    [Arguments("kcap-knowledge", "retired_tool", ToolCategory.Memory)]
    [Arguments("kcap-workitems", "retract_work_relation", ToolCategory.Work)]
    [Arguments("kcap-review", "retired_tool", ToolCategory.Session)]
    public async Task A_retired_tool_keeps_the_category_of_the_server_it_was_recorded_on(string server, string tool, ToolCategory category) =>
        await Assert.That(KcapToolCatalogue.Match($"mcp__{server}__{tool}")!.Category).IsEqualTo(category);

    /// Too common to be kcap's by themselves, so a recording has to name the server.
    [Test]
    [Arguments("pass")]
    [Arguments("message")]
    [Arguments("list_sessions")]
    public async Task An_old_name_any_server_could_use_is_claimed_only_beside_a_kcap_server(string tool) {
        await Assert.That(KcapToolCatalogue.Match(tool)).IsNull();
        await Assert.That(KcapToolCatalogue.Match($"mcp__plugin_kcap_kcap-work__{tool}")).IsNotNull();
    }

    /// The judge has tools of its own under names the toolsets use too.
    [Test]
    [Arguments("mcp__kcap-judge__get_transcript")]
    [Arguments("mcp__kcap_judge__get_transcript")]
    [Arguments("mcp__plugin_kcap_kcap-judge__list_turns")]
    [Arguments("mcp__kcap-flow-result__submit_review_result")]
    [Arguments("mcp__kcap__retired_tool")]
    [Arguments("mcp__my-kcap__get_plan")]
    public async Task A_call_to_no_toolset_is_not_claimed(string name) {
        await Assert.That(KcapToolCatalogue.Match(name)).IsNull();
        await Assert.That(KcapToolCatalogue.ForeignServer(name)).IsNotNull();
    }

    /// A kcap tool the catalogue does not list still reads as ours: category from the server
    /// segment, label from the humanised tool name.
    [Test]
    public async Task An_unlisted_kcap_tool_gets_a_humanised_label_and_its_servers_category() {
        var entry = KcapToolCatalogue.Match("mcp__plugin_kcap_kcap-workitems__retract_work_breakdown")!;
        await Assert.That(entry.Category).IsEqualTo(ToolCategory.Work);
        await Assert.That(entry.Label).IsEqualTo("Retract work breakdown");
        await Assert.That(entry.DetailKey).IsNull();
        await Assert.That(entry.Card).IsEqualTo(ToolCardKind.None);
    }

    [Test]
    [Arguments("mcp__linear__create_issue", "Linear · create issue")]
    [Arguments("mcp__plugin_linear_linear__save_issue", "Linear · save issue")]
    [Arguments("mcp__github__create_pull_request", "Github · create pull request")]
    [Arguments("mcp__claude_ai_Linear__list_issues", "Linear · list issues")]
    public async Task A_foreign_mcp_name_reads_as_server_and_tool(string name, string expected) {
        await Assert.That(KcapToolCatalogue.ForeignLabel(name)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Bash")]
    [Arguments("mcp__")]
    [Arguments("mcp__x")]
    [Arguments("")]
    [Arguments(null)]
    public async Task A_name_without_the_mcp_shape_has_no_foreign_label(string? name) {
        await Assert.That(KcapToolCatalogue.ForeignLabel(name)).IsNull();
    }

    [Test]
    public async Task A_claude_ai_server_chip_is_the_product_name() {
        await Assert.That(KcapToolCatalogue.ForeignServer("mcp__claude_ai_Linear__list_issues")).IsEqualTo("Linear");
        await Assert.That(KcapToolCatalogue.ForeignServer("mcp__plugin_linear_linear__save_issue")).IsEqualTo("Linear");
        await Assert.That(KcapToolCatalogue.ForeignServer("Bash")).IsNull();
        await Assert.That(KcapToolCatalogue.ForeignServer("mcp__plugin_kcap_kcap-plans__get_plan")).IsNull();
    }

    [Test]
    [Arguments("some_tool", "some tool")]
    [Arguments("declare_plan_document", "declare plan document")]
    public async Task A_claude_ai_product_named_like_a_kcap_server_keeps_foreign_labels(string tool, string label) {
        var name = $"mcp__claude_ai_kcap-plans__{tool}";
        await Assert.That(KcapToolCatalogue.ForeignLabel(name)).IsEqualTo($"Kcap plans · {label}");
        await Assert.That(KcapToolCatalogue.ForeignServer(name)).IsEqualTo("Kcap plans");
    }

    [Test]
    public async Task Tool_search_retains_distinct_connectors_with_identical_labels_and_deduplicates_raw_names() {
        const string claude = "mcp__claude_ai_Linear__save_issue";
        const string plugin = "mcp__plugin_linear_linear__save_issue";
        await Assert.That(KcapToolCatalogue.FormatToolSearchQuery($"select:{claude},{plugin},{claude},{plugin}"))
            .IsEqualTo("Linear · save_issue, Linear · save_issue");
    }

    [Test]
    [Arguments("select:mcp__plugin_kcap_kcap-workitems__declare_work_item,mcp__plugin_kcap_kcap-pages__publish_page,mcp__plugin_kcap_kcap-plans__set_plan_tasks",
               "declare_work_item, publish_page, set_plan_tasks")]
    [Arguments("select:mcp__github__search,mcp__linear__search",
               "Github · search, Linear · search")]
    [Arguments("declare_work_item publish_artefact set_plan_tasks",
               "declare_work_item, publish_artefact, set_plan_tasks")]
    [Arguments("create pull request",
               "create pull request")]
    public async Task Tool_search_queries_strip_select_and_mcp_server_prefixes(string query, string expected) {
        await Assert.That(KcapToolCatalogue.IsToolSearch("ToolSearch")).IsTrue();
        await Assert.That(KcapToolCatalogue.IsToolSearch("tool_search")).IsTrue();
        await Assert.That(KcapToolCatalogue.FormatToolSearchQuery(query)).IsEqualTo(expected);
    }
}
