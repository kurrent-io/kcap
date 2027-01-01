using System.Text.Json.Nodes;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>A <c>can_use_tool</c> control request: the tool Claude wants to run and its input.</summary>
internal sealed record ClaudeToolPermissionRequest(string ToolName, JsonNode? Input, string? ToolUseId);
