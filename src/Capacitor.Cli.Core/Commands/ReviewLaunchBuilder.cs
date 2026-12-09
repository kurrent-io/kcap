using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Commands;

/// <summary>
/// Builds a PR-review launch: the prompts with the PR substituted and a vendor-neutral MCP server
/// descriptor for <c>kcap mcp review</c>. For Claude it also writes the temp <c>--mcp-config</c>
/// JSON. The kcap CLI path is passed in because inside the daemon the running process is
/// <c>kcap-daemon</c>, which has no <c>mcp review</c> subcommand.
/// </summary>
public static class ReviewLaunchBuilder {
    /// <summary>The name the review MCP server is registered under, which its tools' names carry.</summary>
    public const string McpServerName = "kcap-review";

    /// <summary>Binds a <c>kcap mcp review</c> started without PR arguments to one PR, as
    /// <c>owner/repo#number</c>: a harness that runs kcap-review from the user's own config passes it on.</summary>
    public const string BoundPrEnvVar = "KCAP_REVIEW_PR";

    public static string BoundPr(string owner, string repo, int prNumber) =>
        $"{owner}/{repo}#{prNumber.ToString(CultureInfo.InvariantCulture)}";

    public static bool TryParseBoundPr(string? value, out string owner, out string repo, out int prNumber) {
        owner = repo = "";
        prNumber = 0;

        if (value?.Split('#') is not [var slug, var number] || slug.Split('/') is not [{ Length: > 0 } o, { Length: > 0 } r]) return false;
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out prNumber) || prNumber <= 0) return false;

        (owner, repo) = (o, r);
        return true;
    }

    public record ReviewMcpServer(string Command, string[] Args, IReadOnlyDictionary<string, string> Env);

    /// <param name="SystemPrompt">The role for a person's own session that asks about the PR.</param>
    public record ReviewLaunch(string? McpConfigPath, string SystemPrompt, ReviewMcpServer Mcp);

    /// <summary>A hosted review's first message: review the PR now, then answer questions.</summary>
    public static string TaskPrompt(string owner, string repo, int prNumber) =>
        Render("prompt-review-task.txt", owner, repo, prNumber);

    /// <summary><c>kcap mcp review</c> bound to one PR.</summary>
    public static ReviewMcpServer McpServer(string cliPath, string baseUrl, string owner, string repo, int prNumber) =>
        new(Command: cliPath,
            Args: ["mcp", "review", "--owner", owner, "--repo", repo, "--pr", prNumber.ToString(CultureInfo.InvariantCulture)],
            Env: new Dictionary<string, string> { [ProfileOverrides.UrlVar] = baseUrl });

    static string Render(string resource, string owner, string repo, int prNumber) =>
        EmbeddedResources.Load(resource)
            .Replace("{prNumber}", prNumber.ToString(CultureInfo.InvariantCulture))
            .Replace("{owner}", owner)
            .Replace("{repo}", repo);

    public static async Task<ReviewLaunch> BuildAsync(
            string vendor, string cliPath, string baseUrl, string owner, string repo, int prNumber) {
        // Render the system prompt first. EmbeddedResources.Load can throw; building
        // the prompt before writing any temp file keeps the file's lifetime fully
        // inside the caller's try/finally so a throw never leaks a path-less file.
        var systemPrompt = Render("prompt-review.txt", owner, repo, prNumber);

        var mcp = McpServer(cliPath, baseUrl, owner, repo, prNumber);

        string? configPath = null;

        if (vendor == "claude") {
            configPath = await WriteClaudeMcpConfigAsync(mcp);
        }

        return new ReviewLaunch(configPath, systemPrompt, mcp);
    }

    static async Task<string> WriteClaudeMcpConfigAsync(ReviewMcpServer mcp) {
        // Use the implicit string -> JsonValue conversion (cast to JsonNode?) rather
        // than JsonValue.Create / collection expressions, which lower to generic
        // Add<T> and trip NativeAOT (IL3050). This matches the existing pattern.
        var argsNode = new JsonArray();

        foreach (var a in mcp.Args) {
            argsNode.Add((JsonNode?)a);
        }

        var envNode = new JsonObject();

        foreach (var kv in mcp.Env) {
            envNode[kv.Key] = kv.Value;
        }

        var mcpConfig = new JsonObject {
            ["mcpServers"] = new JsonObject {
                [McpServerName] = new JsonObject {
                    ["command"] = mcp.Command,
                    ["args"]    = argsNode,
                    ["env"]     = envNode
                }
            }
        };

        var configPath = Path.Combine(Path.GetTempPath(), $"kcap-review-{Guid.NewGuid():N}.json");
        var json       = mcpConfig.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(configPath, json);

        return configPath;
    }
}
