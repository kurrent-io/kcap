using System.Text.RegularExpressions;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Instructions;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.SessionStartMemory;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>Every text that tells an agent or a person about kcap's MCP tools names ones that exist.</summary>
public partial class AgentGuidanceTests {
    /// <summary>Has people write the server entries by hand. Agents fetch it from the main branch whatever kcap they
    /// install, so it registers the single-toolset commands, which every version has.</summary>
    const string RegistersServers = "skill connect-kcap";

    /// <summary>Snake-case words of these texts that are no tool: fields of an answer, options and settings.</summary>
    static readonly HashSet<string> NotTools = [
        "merge_requests", "message_id", "schedule_limit_reached", "search_error", "search_error_kind", "search_unavailable",
        "start_event_number", "start_gate_reason", "start_limit_reached", "update_check", "write_attempt_count", "write_attempt_paths",
    ];

    static string Resource(string name) => File.ReadAllText(Path.Combine(RepoTree.Root(), "src", "Capacitor.Cli.Core", "Resources", name));

    static IEnumerable<string> Resources(string pattern) =>
        Directory.GetFiles(Path.Combine(RepoTree.Root(), "src", "Capacitor.Cli.Core", "Resources"), pattern).Select(f => Path.GetFileName(f)!);

    /// <summary>What an agent reads while it works. Its config may still have one server for each toolset, so these name
    /// tools and not servers.</summary>
    static IEnumerable<(string Surface, string Text)> ReadByAgents() {
        foreach (var skill in Directory.GetFiles(Path.Combine(RepoTree.Root(), "kcap"), "SKILL.md", SearchOption.AllDirectories))
            yield return ($"skill {Path.GetFileName(Path.GetDirectoryName(skill))}", File.ReadAllText(skill));

        foreach (var (toolset, tools) in McpToolsetTools.ByToolset)
        foreach (var tool in tools)
            yield return ($"{tool.Name} of {toolset}", string.Join('\n', [tool.Description, .. tool.InputSchema.Properties.Values.Select(Describe)]));

        yield return ("analytics instructions", McpAnalyticsServer.ServerInstructions);
        yield return ("pages instructions", McpArtefactsServer.ServerInstructions);
        yield return ("pages instructions out of scope", McpArtefactsServer.OutOfScopeInstructions);
        yield return ("pages refusal to share", McpArtefactsServer.PublishSharesNothingMessage);
        yield return ("flows instructions", McpFlowsServer.InstructionsFor(SessionStartAudience.From(HostedAgent.Terminal with { AgentId = "a" }), takesWakeUps: true)!);
        yield return ("handoff instructions", McpHandoffServer.ServerInstructions);
        yield return ("knowledge instructions", McpKnowledgeServer.ServerInstructions);
        yield return ("memory instructions", McpMemoryServer.ServerInstructions);
        yield return ("pass instructions", McpPassServer.ServerInstructions);
        yield return ("plans instructions", McpPlansServer.ServerInstructions);
        yield return ("plans instructions out of scope", McpPlansServer.OutOfScopeInstructions);
        yield return ("review instructions", McpReviewServer.ServerInstructions);
        yield return ("sessions instructions", McpSessionsServer.ServerInstructions);
        yield return ("sharing instructions", McpSharingServer.ServerInstructions);
        yield return ("work item instructions", McpWorkItemsServer.ServerInstructions);
        yield return ("work item instructions out of scope", McpWorkItemsServer.OutOfScopeInstructions);

        yield return ("installed instructions", KcapAgentInstructions.Body);
        yield return ("work items reminder", WorkItemsNudgeEmitter.Build("s1")!);
        yield return ("plans reminder", PlansNudgeEmitter.Build("s1")!);
        yield return ("plan ledger reminder", new ClaudeTaskListEvent(Guid.Empty.ToString("N"), ClaudeTaskListEvent.Moment.Created, FromLedger: true).Nudge()!);
        yield return ("next-work guidance", NextWorkEmitter.InstructionOnly + NextWorkEmitter.StartAgentOffer);
        yield return ("completion reminder", ClaudeCompletionNudge.BlockDecision);
        yield return ("wake-up reminder", SessionStartFlowsLane.WakeUpNudge);
        yield return ("flows reminder", SessionStartFlowsLane.Header + SessionStartFlowsLane.Footer);

        static string Describe(McpSchemaProperty property) => string.Join('\n',
            [property.Description, .. property.Items is { } items ? [Describe(items)] : (string[])[], .. property.Properties?.Values.Select(Describe) ?? []]);
    }

    static IEnumerable<(string Surface, string Text)> All() => [
        .. ReadByAgents(),
        ("plugin README", File.ReadAllText(Path.Combine(RepoTree.KcapDir(), "README.md"))),
        .. Resources("help-*.txt").Select(f => (f, Resource(f))),
        // The judge's server has tools of its own, a get_transcript among them.
        .. Resources("prompt-*.txt").Where(f => !f.StartsWith("prompt-eval-", StringComparison.Ordinal)).Select(f => (f, Resource(f))),
    ];

    static async Task AssertNoneAsync(IEnumerable<(string Surface, string Text)> texts, Func<string, IEnumerable<string>> wrongIn) {
        var wrong = texts.SelectMany(t => wrongIn(t.Text).Distinct(), (t, found) => $"{t.Surface}: {found}").ToList();

        await Assert.That(wrong).IsEmpty().Because(string.Join('\n', wrong));
    }

    /// <summary>A PR review runs with a server of that one toolset bound to its PR, and its prompts say so.</summary>
    static bool IsPrReviewPrompt(string surface) => surface.StartsWith("prompt-review", StringComparison.Ordinal);

    [Test]
    public async Task A_pr_reviews_prompts_name_the_server_it_is_launched_with() {
        var prompts = All().Where(t => IsPrReviewPrompt(t.Surface)).ToList();

        await Assert.That(prompts).IsNotEmpty();
        foreach (var (surface, text) in prompts)
            await Assert.That(ServerName().Matches(text).Select(m => m.Value).Distinct()).IsEquivalentTo([ReviewLaunchBuilder.McpServerName]).Because(surface);
    }

    /// <summary>A skill's folder is called <c>kcap-pages</c> where agents share one, so the README's list of skills is left out.</summary>
    [Test]
    public async Task No_text_names_a_server_that_was_replaced() =>
        await AssertNoneAsync(All().Where(t => t.Surface != RegistersServers && !IsPrReviewPrompt(t.Surface)), text => ServerName().Matches(SharedSkillName().Replace(text, "")).Select(m => m.Value).Where(KcapMcpReplacements.ByOldName.ContainsKey));

    [Test]
    public async Task What_an_agent_reads_names_tools_and_no_server() =>
        await AssertNoneAsync(ReadByAgents().Where(t => t.Surface != RegistersServers),
            text => ServerName().Matches(text).Select(m => m.Value).Concat(OldCommand().Matches(text).Select(m => m.Value)));

    /// <summary>What these texts call each toolset. It holds whichever server the config has the toolset on.</summary>
    static readonly Dictionary<string, string> Subjects = KcapMcpToolsets.Names.ToDictionary(t => t, t => t switch {
        "workitems" => "kcap work items",
        "review"    => "kcap PR review",
        _           => $"kcap {t}",
    });

    [Test]
    public async Task A_toolsets_instructions_and_its_servers_description_call_it_what_the_skills_do() {
        foreach (var (toolset, subject) in Subjects) {
            await Assert.That(KcapMcpServers.All.Single(s => s.Toolsets.Contains(toolset)).Description!).Contains(subject);

            // Flows has no instructions in most sessions, so that none steers an agent to a paid one. Its server's name says it.
            if (toolset == "flows") continue;

            var surface = toolset == "workitems" ? "work item instructions" : $"{toolset} instructions";
            await Assert.That(ReadByAgents().Single(t => t.Surface == surface).Text).Contains(subject);
        }
    }

    [Test]
    public async Task No_text_an_agent_reads_leaves_open_which_of_kcaps_tools_it_means() =>
        await AssertNoneAsync(ReadByAgents().Where(t => t.Surface != RegistersServers), text => Unspecific().Matches(text).Select(m => m.Value));

    [Test]
    public async Task No_text_names_a_tool_by_the_name_it_gave_up() =>
        await AssertNoneAsync(All(), text => OldToolName().Matches(text).Select(m => m.Value));

    [Test]
    public async Task No_text_names_a_tool_no_server_has() {
        var known = McpToolsetTools.ByToolset.Values.SelectMany(t => t).SelectMany(t => (string[])[t.Name, .. Arguments(t.InputSchema.Properties)])
            .Concat(McpFlowResultServer.BuildToolsList().Select(t => t.Name)).Concat(NotTools).ToHashSet();

        await AssertNoneAsync(All(), text => ToolLike().Matches(text).Select(m => m.Value).Where(name => !known.Contains(name)));

        static IEnumerable<string> Arguments(Dictionary<string, McpSchemaProperty> properties) =>
            properties.SelectMany(p => (string[])[p.Key, .. Arguments(p.Value.Properties ?? p.Value.Items?.Properties ?? [])]);
    }

    [GeneratedRegex(@"\bkcap-(?:artefacts|review|sessions|analytics|workitems|plans|handoff|memory|pages|pass|work|knowledge|sharing|flows)(?![\w-])")]
    private static partial Regex ServerName();

    [GeneratedRegex(@"\bkcap's\s+MCP\s+(?:tools|servers?)\b|\b(?:a|your)\s+kcap\s+(?:MCP\s+)?tools?\b|(?<!kcap )\bflows\s+MCP\s+tools\b|^Use these tools\b", RegexOptions.IgnoreCase)]
    private static partial Regex Unspecific();

    /// <summary>A command names a server too: it is what an old config runs, and not what today's does.</summary>
    [GeneratedRegex(@"\bkcap mcp (?:artefacts|review|sessions|analytics|workitems|plans|handoff|memory|pages|pass|knowledge|sharing|flows)\b")]
    private static partial Regex OldCommand();

    [GeneratedRegex(@"(?m)^- `[a-z-]+` / `kcap-[a-z-]+`")]
    private static partial Regex SharedSkillName();

    /// <summary>Two of them are ordinary words, one of them also an argument, so as code or as an entry of a list of tools only.</summary>
    [GeneratedRegex(@"(?m)\b(?:get_transcript|list_sessions|search_context|get_file_context|what_else)\b|`pass`|^ {4}(?:pass|message) {2,}")]
    private static partial Regex OldToolName();

    [GeneratedRegex(@"\b(?:add|adjust|append|approve|archive|await|cancel|catch|claim|close|continue|create|curate|declare|detach|dismiss|edit|find|get|leave|link|list|merge|message|pass|publish|query|release|remove|reopen|request|rescope|restore|retract|save|schedule|search|send|set|settle|start|submit|transition|update|write)_[a-z_]+\b")]
    private static partial Regex ToolLike();
}
