using System.Text.Json.Nodes;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>The answer to a <c>can_use_tool</c> request. An allow may carry a rewritten input.</summary>
internal sealed record ClaudeToolPermissionDecision(bool Allowed, JsonNode? UpdatedInput = null, string? Message = null) {
    public static ClaudeToolPermissionDecision Allow(JsonNode? updatedInput = null) => new(true, updatedInput);

    public static ClaudeToolPermissionDecision Deny(string message) => new(false, null, message);
}
