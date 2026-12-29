using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Kiro;

/// <summary>
/// The limits of one unattended reviewer on Kiro Crew's engine, sent as an agent profile with <c>session/new</c>.
/// It reads and searches the review's folder, calls the tools this launch injected, and nothing else.
/// </summary>
internal sealed class KiroCrewReviewerProfile(IReadOnlyList<AcpMcpServerSpec> injected, LaunchIdentity identity) {
    /// <summary>Keeps the branch's own agents, hooks, steering and MCP servers from loading.</summary>
    internal const string WorkspaceTrustArgument = "--workspace-trust=untrusted";

    static readonly string[] ReadTools = ["read_file", "list_directory", "file_search", "grep_search"];

    static readonly string[] DeniedCapabilities = [
        "fs_write", "shell", "web_fetch", "web_search", "subagent", "skill", "power", "context", "diagnostics", "workflow", "sessions"
    ];

    /// <summary>Carries the launch's random name, so the branch under review cannot ship a profile that replaces this one.</summary>
    string Id => $"reviewer-{identity.ResultChannelWireName}";

    internal JsonObject SessionNewMeta() => new() {
        ["kiro"] = new JsonObject {
            ["customAgents"] = new JsonArray(new JsonObject {
                ["id"]              = Id,
                ["description"]     = "A read-only code reviewer that reports through its result tool.",
                ["prompt"]          = "You review code. You can read and search the files in this folder, and you report through your result tool.",
                ["tools"]           = Strings([.. ReadTools, .. injected.Select(server => $"@{server.Name}")]),
                ["includeMcpJson"]  = false,
                ["includePowers"]   = false,
                ["permissions"]     = new JsonObject { ["rules"] = Rules() }
            })
        }
    };

    JsonArray Rules() {
        var tools = KiroReviewerTrustList.NamespacedEntries(injected, identity).Select(entry => entry[1..]);
        var rules = new JsonArray([.. DeniedCapabilities.Select(capability => (JsonNode)Rule(capability, "deny"))]);

        // A deny beats an allow, so the folder is excluded from the first rule as well as allowed by the second.
        rules.Add((JsonNode)Rule("fs_read", "deny", ["**"], exclude: ["./**"]));
        rules.Add((JsonNode)Rule("fs_read", "allow", ["./**"]));
        rules.Add((JsonNode)Rule("mcp", "allow", [.. tools]));

        return rules;
    }

    static JsonObject Rule(string capability, string effect, string[]? match = null, string[]? exclude = null) {
        var rule = new JsonObject { ["capability"] = capability, ["effect"] = effect };
        if (match is not null) rule["match"] = Strings(match);
        if (exclude is not null) rule["exclude"] = Strings(exclude);

        return rule;
    }

    static JsonArray Strings(string[] values) => new([.. values.Select(value => (JsonNode)value)]);

    /// <summary>Switches the session to this profile and confirms its limits. The engine drops a profile it cannot
    /// read, and answers a switch to one it does not have as a success, without a word in either case.</summary>
    internal async Task ApplyAsync(AcpConnection connection, string sessionId, string folder, CancellationToken ct) {
        await connection.RequestAsync("session/set_mode", Params(new() { ["sessionId"] = sessionId, ["modeId"] = Id }), ct).ConfigureAwait(false);

        await RequireAsync("shell", "git status", "deny").ConfigureAwait(false);
        await RequireAsync("fs_write", Path.Combine(folder, "kcap-check"), "deny").ConfigureAwait(false);
        await RequireAsync("fs_read", Path.GetFullPath(Path.Combine(folder, "..", "kcap-check")), "deny").ConfigureAwait(false);
        await RequireAsync("fs_read", Path.Combine(folder, "kcap-check"), "allow").ConfigureAwait(false);

        async Task RequireAsync(string capability, string resource, string expected) {
            string? effect;
            try {
                var answer = await connection.RequestAsync("_kiro/permissions/explain", Params(new() {
                    ["sessionId"] = sessionId, ["capability"] = capability, ["resource"] = resource
                }), ct).ConfigureAwait(false);
                effect = answer.Str("effect");
            } catch (AcpRpcException error) {
                effect = AcpHostedAgentRuntime.SanitizeForForward(error.Message);
            }

            if (effect != expected)
                throw new InvalidOperationException(
                    $"kiro_reviewer_profile_not_applied: Kiro Crew's engine did not take the reviewer's limits. Asked whether "
                  + $"{capability} is limited as sent, it answered '{effect ?? "nothing"}' where '{expected}' was expected, so the "
                  + "review was stopped before it started. Update Kiro Crew, or install kiro-cli for the daemon user.");
        }
    }

    static JsonElement Params(JsonObject value) => JsonElement.Parse(value.ToJsonString());
}
