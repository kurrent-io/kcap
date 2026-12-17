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

    static readonly string[] BuiltInTools = [
        "read_file", "grep", "edit", "write_file", "bash", "powershell", "git_bash", "process*", "todo", "web_search", WebFetch
    ];

    internal static readonly UnattendedToolAdmitter Admitter = new(AdmittedFor, IsAdmitted: null);

    internal static IReadOnlyDictionary<string, string> Environment(IReadOnlyList<AcpMcpServerSpec> injected, LaunchIdentity identity) {
        var enabled = new JsonArray();
        // Smart Approve can refuse a kcap tool without a prompt the daemon could answer, and web_fetch
        // otherwise always prompts.
        var permissions = new JsonObject { [WebFetch] = AlwaysAllowed() };

        foreach (var tool in BuiltInTools) enabled.Add((JsonNode)tool);

        // One tool, two spellings: the tool list has the server's name normalized, the permissions have it raw.
        foreach (var (server, tool) in Tools(injected, identity)) {
            enabled.Add((JsonNode)$"{Normalized(server)}_{tool}");
            permissions[$"{server}_{tool}"] = AlwaysAllowed();
        }

        return new Dictionary<string, string>(StringComparer.Ordinal) {
            ["VIBE_DEFAULT_APPROVAL_POLICY"] = Mode,
            ["VIBE_BYPASS_TOOL_PERMISSIONS"] = "false",
            // A custom agent brings its own tool list, which put the user's MCP servers back.
            ["VIBE_DEFAULT_AGENT"]           = "default",
            // A subagent wrote outside the worktree where the main agent was refused.
            ["VIBE_ENABLE_SUBAGENTS"]        = "false",
            ["VIBE_ENABLED_TOOLS"]           = enabled.ToJsonString(),
            ["VIBE_TOOLS"]                   = permissions.ToJsonString()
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

    static JsonObject AlwaysAllowed() => new() { ["permission"] = "always" };

    static string Normalized(string server) => server.Replace('-', '_');
}
