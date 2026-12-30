using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Pages;

namespace Capacitor.Cli.Commands;

/// <summary>What the page comment tools send: the agent posting, named as the server records vendors, and the routes a
/// comment id may reach.</summary>
static class PageCommentRequests {
    /// <summary>The agent above this process, by the name the server records it under: the process names of two vendors
    /// differ from their ids.</summary>
    public static string? AgentOf(CodingAgentAncestor? nearest) => nearest?.Vendor switch {
        null           => null,
        "cursor-agent" => "cursor",
        "agy"          => "antigravity",
        var vendor     => vendor
    };

    /// <summary>The driving agent from this server's registration stamp, or the environment Claude Code and Codex export,
    /// else the agent process above it. An IDE starts the server under its own helper processes, so there only the stamp
    /// can tell.</summary>
    public static string? AgentFor(string? driverArg, Func<string, string?> getEnv, Func<CodingAgentAncestor?> nearestAgent) =>
        DriverVendor.Infer(driverArg, getEnv, nearestAgent) ?? AgentOf(nearestAgent());

    public static string CommentsUrl(string baseUrl, JsonObject? args) {
        var raw = McpToolArguments.RequireString(args, "page_id");
        var id  = PageReference.ParseId(raw) ?? throw new ArgumentException("'page_id' is not a page id or a page URL.");

        return $"{baseUrl}/api/artefacts/{Uri.EscapeDataString(id)}/comments";
    }

    public static string CommentUrl(string baseUrl, JsonObject? args, string suffix = "") {
        var id = McpToolArguments.RequireString(args, "comment_id");

        // Escaping alone leaves "." and ".." to walk out of the route.
        if (id is "." or ".." || id.Contains('/') || id.Contains('\\'))
            throw new ArgumentException("'comment_id' is not a valid comment id.");

        return $"{baseUrl}/api/artefacts/comments/{Uri.EscapeDataString(id)}{suffix}";
    }

    public static JsonObject PostBody(JsonObject? args, string agent) {
        var body = new JsonObject { ["text"] = McpToolArguments.RequireString(args, "text"), ["agent"] = agent };

        if (McpToolArguments.OptionalString(args, "quote") is { Length: > 0 } quote) body["quote"] = quote;

        if (McpToolArguments.TryReadInt(args, "version", out var version)) {
            if (version < 1) throw new ArgumentException("'version' must be 1 or more.");

            body["version"] = version;
        }

        return body;
    }
}
