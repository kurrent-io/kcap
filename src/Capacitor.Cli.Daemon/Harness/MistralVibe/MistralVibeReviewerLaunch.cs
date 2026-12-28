using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Acp;

namespace Capacitor.Cli.Daemon.Harness.MistralVibe;

/// <summary>
/// What a Vibe review launch is given: the environment that fixes its approval mode and its tools. Vibe ranks
/// its environment above the user's and the repository's config files, so neither can loosen it.
/// </summary>
internal static class MistralVibeReviewerLaunch {
    /// <summary>Vibe's own model judges each call, as Claude's auto mode does. It is a judgement, not a
    /// boundary: a command told to write outside the worktree can get through.</summary>
    internal const string Mode = "smart-approve";

    const string WebFetch = "web_fetch";

    static readonly string[] Shells = ["bash", "powershell", "git_bash"];

    // Exact names: Vibe matches these as patterns against MCP tools too. Its process tools come with the shells.
    static readonly string[] BuiltInTools = [
        "read_file", "grep", "edit", "write_file", .. Shells, "todo", "web_search", WebFetch
    ];

    // Vibe's own default list of commands that only read.
    static readonly string[] ReadOnlyCommands = [
        "cd", "echo", "git diff", "git log", "git status", "tree", "whoami", "basename", "cat", "comm", "cut", "date", "diff",
        "dirname", "du", "file", "find", "fmt", "fold", "grep", "head", "join", "jq", "less", "ls", "md5sum", "more", "nl", "od",
        "paste", "pwd", "readlink", "sha1sum", "sha256sum", "shasum", "sort", "stat", "sum", "tac", "tail", "tr", "uname", "uniq",
        "wc", "which"
    ];

    internal static readonly UnattendedToolAdmitter Admitter = new(AdmittedFor, IsAdmitted: null);

    internal static IReadOnlyDictionary<string, string> Environment(IReadOnlyList<AcpMcpServerSpec> injected, LaunchIdentity identity) {
        var enabled = new JsonArray();
        var tools   = BuiltInToolSettings();

        foreach (var tool in BuiltInTools) enabled.Add((JsonNode)tool);

        // One tool, two spellings: the tool list has the server's name normalized, the permissions have it raw.
        foreach (var (server, tool) in Tools(injected, identity)) {
            enabled.Add((JsonNode)$"{Normalized(server)}_{tool}");
            // Smart Approve can refuse a kcap tool without a prompt the daemon could answer.
            tools[$"{server}_{tool}"] = new JsonObject { ["permission"] = "always" };
        }

        return new Dictionary<string, string>(StringComparer.Ordinal) {
            ["VIBE_DEFAULT_APPROVAL_POLICY"] = Mode,
            ["VIBE_BYPASS_TOOL_PERMISSIONS"] = "false",
            // A custom agent brings its own tool list, which put the user's MCP servers back.
            ["VIBE_DEFAULT_AGENT"]           = "default",
            // A subagent wrote outside the worktree where the main agent was refused.
            ["VIBE_ENABLE_SUBAGENTS"]        = "false",
            ["VIBE_ENABLED_TOOLS"]           = enabled.ToJsonString(),
            ["VIBE_TOOLS"]                   = tools.ToJsonString()
        };
    }

    /// <summary>The injected tools as a <c>tool_call</c> names them in <c>_meta.tool_name</c>.</summary>
    internal static IReadOnlySet<string> AdmittedFor(IReadOnlyList<AcpMcpServerSpec> injected, LaunchIdentity identity) =>
        Tools(injected, identity).Select(t => $"mcp_{Normalized(t.Server)}.{t.Tool}").ToHashSet(StringComparer.Ordinal);

    static IEnumerable<(string Server, string Tool)> Tools(IReadOnlyList<AcpMcpServerSpec> injected, LaunchIdentity identity) {
        foreach (var server in injected) {
            var tools = InjectedReviewTools.Find(server, identity)
                ?? throw new InvalidOperationException(
                    $"mistral_vibe_reviewer_unknown_server: injected MCP server '{server.Name}' has no entry in the "
                  + "review-flow unattended-safe tool table, so its tools cannot be allowed.");

            foreach (var tool in tools) yield return (server.Name, tool);
        }
    }

    /// <summary>Vibe merges a tool's settings key by key across its config layers, so every key that can let a
    /// call past Smart Approve is set here: one left out keeps what the user or the repository gave it. <c>denylist</c> and <c>sensitive_patterns</c>
    /// are left out for that reason: they can only refuse a call or have it judged.</summary>
    static JsonObject BuiltInToolSettings() {
        var tools = new JsonObject {
            // Always prompts otherwise.
            [WebFetch]       = new JsonObject { ["permission"] = "always" },
            ["read_file"]    = new JsonObject { ["permission"] = "always", ["allowlist"] = new JsonArray() },
            ["grep"]         = new JsonObject { ["permission"] = "always", ["allowlist"] = new JsonArray() },
            ["edit"]         = WorktreeOnly(),
            ["write_file"]   = WorktreeOnly()
        };

        foreach (var shell in Shells) {
            tools[shell] = new JsonObject {
                ["permission"] = "ask",
                ["allowlist"]  = new JsonArray([.. ReadOnlyCommands.Select(c => (JsonNode)c)])
            };
        }

        return tools;
    }

    static JsonObject WorktreeOnly() => new() {
        ["permission"] = "ask", ["allowlist"] = new JsonArray(), ["outside_workdir"] = "deny"
    };

    static string Normalized(string server) => server.Replace('-', '_');
}
