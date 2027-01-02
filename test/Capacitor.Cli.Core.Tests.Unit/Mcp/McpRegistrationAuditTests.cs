using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

/// <summary>
/// Pins the structural (never name-only) duplicate classification over Claude's user config:
/// only a semantically canonical user-scope copy of a plugin-shipped kcap server is a removable
/// duplicate; a divergent same-name entry is a conflict and must be preserved — same name does
/// not imply ownership.
/// </summary>
public class McpRegistrationAuditTests {
    [Test]
    public async Task Detects_user_scope_canonical_duplicate_of_a_plugin_server() {
        const string json = """
        { "mcpServers": { "kcap-flows": { "type": "stdio", "command": "kcap", "args": ["mcp","--toolsets","flows"] } } }
        """;

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json);

        await Assert.That(findings.Count).IsEqualTo(1);
        await Assert.That(findings[0].Name).IsEqualTo("kcap-flows");
        await Assert.That(findings[0].Scope).IsEqualTo(McpRegistrationAudit.UserScope);
        await Assert.That(findings[0].Issue).IsEqualTo(McpRegistrationIssue.CanonicalDuplicate);
    }

    [Test]
    public async Task Detects_project_scope_canonical_duplicate() {
        const string json = """
        { "projects": { "/w/repo": { "mcpServers": {
            "kcap-work": { "command": "kcap", "args": ["mcp","--toolsets","workitems,plans,sessions,review,handoff,analytics"], "cwd": "/w/repo" } } } } }
        """;

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json);

        await Assert.That(findings.Count).IsEqualTo(1);
        await Assert.That(findings[0].Scope).IsEqualTo("projects[/w/repo]");
        await Assert.That(findings[0].Issue).IsEqualTo(McpRegistrationIssue.CanonicalDuplicate);
    }

    [Test]
    public async Task Cosmetic_fields_do_not_break_canonical_classification() {
        // description + empty env are what the shipped plugin/older registrations carry.
        const string json = """
        { "mcpServers": { "kcap-work": {
            "command": "kcap", "args": ["mcp","--toolsets","workitems,plans,sessions,review,handoff,analytics"], "description": "anything", "env": {} } } }
        """;

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json);
        await Assert.That(findings[0].Issue).IsEqualTo(McpRegistrationIssue.CanonicalDuplicate);
    }

    [Test]
    [Arguments("""{ "command": "kcap", "args": ["mcp","flows"], "env": { "KCAP_URL": "https://x" } }""")] // custom env
    [Arguments("""{ "command": "/some/other/tool", "args": ["mcp","flows"] }""")]                          // foreign command
    [Arguments("""{ "command": "kcap", "args": ["mcp","memory"] }""")]                                     // wrong args for name
    [Arguments("""{ "command": "kcap", "args": ["mcp","flows"], "custom": true }""")]                      // extra field
    [Arguments("""{ "command": "kcap", "args": ["mcp","flows","--extra"] }""")]                            // extra arg
    [Arguments("""{ "command": "kcap", "args": ["mcp","flows","--driver","cursor"] }""")]                  // a --driver stamp lives in the harness's OWN config (owned via its marker), never in Claude's — if one appears here it is a customization to preserve, not a removable duplicate
    [Arguments("""{ "command": "kcap", "args": ["mcp","flows"], "cwd": "/some/other/repo" }""")]           // arbitrary cwd redirects execution context
    public async Task Divergent_same_name_entry_is_a_conflict_and_never_removed(string entryJson) {
        var json = $$"""{ "mcpServers": { "kcap-flows": {{entryJson}} } }""";

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json);
        await Assert.That(findings.Count).IsEqualTo(1);
        await Assert.That(findings[0].Issue).IsEqualTo(McpRegistrationIssue.Conflict);

        // Conflict preservation: removal must leave the divergent entry byte-identical.
        var removed = McpRegistrationAudit.RemoveClaudeDuplicates(json);
        var servers = (JsonObject)JsonNode.Parse(removed)!["mcpServers"]!;
        await Assert.That(servers.ContainsKey("kcap-flows")).IsTrue();
        await Assert.That(JsonNode.DeepEquals(servers["kcap-flows"], JsonNode.Parse(entryJson))).IsTrue();
    }

    /// <summary>
    /// cwd changes execution context (repo scoping), so it is never blanket-cosmetic: canonical
    /// only as the shipped <c>${CLAUDE_PROJECT_DIR}</c> placeholder on a server that requires a
    /// project cwd, or — project scope — the project's own path (what the placeholder expands to).
    /// A wrong path, or ANY cwd on a server that takes none, is a customization to preserve.
    /// </summary>
    [Test]
    public async Task Cwd_is_canonical_only_as_the_placeholder_or_the_projects_own_path() {
        // User scope: placeholder OK (the shipped plugin shape); kcap registered kcap-review without one.
        const string json = """
        { "mcpServers": {
            "kcap-flows":  { "command": "kcap", "args": ["mcp","--toolsets","flows"], "cwd": "${CLAUDE_PROJECT_DIR}" },
            "kcap-review": { "command": "kcap", "args": ["mcp","review"], "cwd": "${CLAUDE_PROJECT_DIR}" } },
          "projects": { "/w/repo": { "mcpServers": {
            "kcap-sessions": { "command": "kcap", "args": ["mcp","sessions"], "cwd": "/w/repo" },
            "kcap-memory":   { "command": "kcap", "args": ["mcp","memory"], "cwd": "/other/repo" } } } } }
        """;

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json);

        await Assert.That(findings.Single(f => f.Name == "kcap-flows").Issue).IsEqualTo(McpRegistrationIssue.CanonicalDuplicate);
        await Assert.That(findings.Single(f => f.Name == "kcap-review").Issue).IsEqualTo(McpRegistrationIssue.Conflict);   // no-cwd server
        await Assert.That(findings.Single(f => f.Name == "kcap-sessions").Issue).IsEqualTo(McpRegistrationIssue.OldRegistration); // == project key
        await Assert.That(findings.Single(f => f.Name == "kcap-memory").Issue).IsEqualTo(McpRegistrationIssue.Conflict);   // != project key

        // And removal honors the same split.
        var removed = McpRegistrationAudit.RemoveClaudeDuplicates(json);
        var root = (JsonObject)JsonNode.Parse(removed)!;
        await Assert.That(((JsonObject)root["mcpServers"]!).ContainsKey("kcap-flows")).IsFalse();
        await Assert.That(((JsonObject)root["mcpServers"]!).ContainsKey("kcap-review")).IsTrue();
        var project = (JsonObject)root["projects"]!["/w/repo"]!["mcpServers"]!;
        await Assert.That(project.ContainsKey("kcap-sessions")).IsFalse();
        await Assert.That(project.ContainsKey("kcap-memory")).IsTrue();
    }

    /// <summary>What kcap wrote when each toolset had a server of its own adds a second copy of tools the plugin's servers
    /// have, so it goes like a duplicate. One the user changed is theirs.</summary>
    [Test]
    [Arguments("kcap-plans",     """{ "command": "kcap", "args": ["mcp","plans"] }""",                                   McpRegistrationIssue.OldRegistration)]
    [Arguments("kcap-artefacts", """{ "command": "kcap", "args": ["mcp","artefacts"] }""",                               McpRegistrationIssue.OldRegistration)]
    [Arguments("kcap-sharing",   """{ "command": "kcap", "args": ["mcp","sharing"] }""",                                 McpRegistrationIssue.OldRegistration)]
    [Arguments("kcap-plans",     """{ "command": "kcap", "args": ["mcp","plans"], "env": { "KCAP_URL": "https://x" } }""", McpRegistrationIssue.Conflict)]
    [Arguments("kcap-plans",     """{ "command": "kcap", "args": ["mcp","--toolsets","plans"] }""",                      McpRegistrationIssue.Conflict)]
    public async Task An_old_registration_is_removable_and_an_edited_one_is_not(string name, string entry, McpRegistrationIssue issue) {
        var json = $$"""{ "mcpServers": { "{{name}}": {{entry}} } }""";

        await Assert.That(McpRegistrationAudit.FindClaudeDuplicates(json).Single().Issue).IsEqualTo(issue);
        await Assert.That(((JsonObject)JsonNode.Parse(McpRegistrationAudit.RemoveClaudeDuplicates(json))!).ToJsonString().Contains(name))
            .IsEqualTo(issue is McpRegistrationIssue.Conflict);
    }

    /// <summary>A server that left toolsets to entries of the user's is still kcap's, and the plugin's has all it has.</summary>
    [Test]
    [Arguments("""["mcp","--toolsets","workitems,sessions,review,handoff,analytics"]""", McpRegistrationIssue.CanonicalDuplicate)]
    [Arguments("""["mcp","--toolsets","workitems,memory"]""", McpRegistrationIssue.Conflict)]
    [Arguments("""["mcp","--toolsets","workitems","--read-only"]""", McpRegistrationIssue.Conflict)]
    public async Task A_server_with_fewer_toolsets_is_a_duplicate(string args, McpRegistrationIssue issue) =>
        await Assert.That(McpRegistrationAudit.FindClaudeDuplicates($$"""{ "mcpServers": { "kcap-work": { "command": "kcap", "args": {{args}} } } }""").Single().Issue)
            .IsEqualTo(issue);

    [Test]
    public async Task Kcap_entries_are_read_however_the_harness_spells_them_and_whoever_wrote_them() {
        var servers = McpRegistrationAudit.ReadKcapServers("""
            { "mcpServers": {
                "kcap-plans":   { "command": "/opt/kcap", "args": ["mcp","plans"], "env": { "A": "1" } },
                "kcap-flows":   { "command": "kcap", "args": ["mcp","flows","--driver","cursor"], "disabled": true },
                "kcap-sharing": { "command": "kcap", "args": ["mcp","--toolsets","pages,sharing,pass"] },
                "kcap-review":  { "command": "npx", "args": ["mcp","review"] },
                "kcap-memory":  { "url": "https://x" },
                "mine":         { "command": "kcap", "args": ["mcp","plans"] } } }
            """);

        await Assert.That(servers.Select(s => $"{s.Name} {s.Command} {s.OldToolset ?? "-"} {s.Enabled}")).IsEquivalentTo([
            "kcap-plans /opt/kcap plans True", "kcap-flows kcap flows False", "kcap-sharing kcap - True", "kcap-review npx - True"]);

        // OpenCode keeps the whole command in one array, and turns a server off its own way.
        var opencode = McpRegistrationAudit.ReadKcapServers("""{ "mcp": { "kcap-memory": { "command": ["kcap","mcp","memory"], "enabled": false } } }""", "mcp").Single();
        await Assert.That((opencode.OldToolset, opencode.Enabled)).IsEqualTo(("memory", false));
        await Assert.That(McpRegistrationAudit.ReadKcapServers("not json")).IsEmpty();
    }

    [Test]
    public async Task Ignores_non_kcap_servers_and_absent_block() {
        await Assert.That(McpRegistrationAudit.FindClaudeDuplicates("""{ "mcpServers": { "other": {} } }""")).IsEmpty();
        await Assert.That(McpRegistrationAudit.FindClaudeDuplicates("{}")).IsEmpty();
        await Assert.That(McpRegistrationAudit.FindClaudeDuplicates("not json at all")).IsEmpty();
        await Assert.That(McpRegistrationAudit.FindClaudeDuplicates("[1,2]")).IsEmpty();
    }

    [Test]
    public async Task Resolved_native_path_command_is_canonical_only_when_it_matches_exactly() {
        const string json = """
        { "mcpServers": {
            "kcap-work":      { "command": "/opt/kcap/bin/kcap", "args": ["mcp","--toolsets","workitems,plans,sessions,review,handoff,analytics"] },
            "kcap-knowledge": { "command": "/somewhere/else/kcap", "args": ["mcp","--toolsets","memory,knowledge"] } } }
        """;

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json, nativeBinaryPath: "/opt/kcap/bin/kcap");

        var work      = findings.Single(f => f.Name == "kcap-work");
        var knowledge = findings.Single(f => f.Name == "kcap-knowledge");
        await Assert.That(work.Issue).IsEqualTo(McpRegistrationIssue.CanonicalDuplicate);
        await Assert.That(knowledge.Issue).IsEqualTo(McpRegistrationIssue.Conflict); // different path → preserved
    }

    [Test]
    public async Task Remove_strips_only_canonical_duplicates_and_preserves_the_rest() {
        const string json = """
        {
          "keep": 1,
          "mcpServers": {
            "kcap-flows": { "command": "kcap", "args": ["mcp","flows"] },
            "kcap-memory": { "command": "kcap", "args": ["mcp","memory"], "env": { "X": "1" } },
            "other": { "command": "npx" }
          },
          "projects": { "/w/repo": { "mcpServers": {
            "kcap-review": { "command": "kcap", "args": ["mcp","review"] } } } }
        }
        """;

        var result = McpRegistrationAudit.RemoveClaudeDuplicates(json);
        var root = (JsonObject)JsonNode.Parse(result)!;

        await Assert.That((int)root["keep"]!).IsEqualTo(1);
        var servers = (JsonObject)root["mcpServers"]!;
        await Assert.That(servers.ContainsKey("kcap-flows")).IsFalse();   // canonical → removed
        await Assert.That(servers.ContainsKey("kcap-memory")).IsTrue();   // conflict (custom env) → preserved
        await Assert.That(servers.ContainsKey("other")).IsTrue();         // foreign → preserved

        var projectServers = (JsonObject)root["projects"]!["/w/repo"]!["mcpServers"]!;
        await Assert.That(projectServers.ContainsKey("kcap-review")).IsFalse(); // project scope cleaned too
    }

    [Test]
    public async Task Remove_returns_input_unchanged_when_unparseable() {
        await Assert.That(McpRegistrationAudit.RemoveClaudeDuplicates("{ not json")).IsEqualTo("{ not json");
    }

    [Test]
    public async Task IsCanonicalKcapEntry_rejects_unknown_names_and_non_objects() {
        var canonical = JsonNode.Parse("""{ "command": "kcap", "args": ["mcp","flows"] }""");
        await Assert.That(McpRegistrationAudit.IsCanonicalKcapEntry("my-flows", canonical, null)).IsFalse();
        await Assert.That(McpRegistrationAudit.IsCanonicalKcapEntry("kcap-flows", JsonNode.Parse("\"str\""), null)).IsFalse();
        await Assert.That(McpRegistrationAudit.IsCanonicalKcapEntry("kcap-flows", null, null)).IsFalse();
        await Assert.That(McpRegistrationAudit.IsCanonicalKcapEntry(null, canonical, null)).IsFalse();
    }
}
