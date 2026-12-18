using System.Text.Json.Nodes;

namespace Capacitor.Cli.Commands;

/// <summary>The <c>tools/call</c> this server is answering, in the flow that answers it. A harness that tells a
/// server nothing of its session can still be matched to the session that made the call.</summary>
static class McpCurrentCall {
    internal readonly record struct Call(string Tool, JsonNode? Arguments);

    static readonly AsyncLocal<Call?> Current = new();

    internal static Call? Value => Current.Value;

    internal static void Enter(JsonObject request) =>
        Current.Value = request["params"] is JsonObject p && p["name"] is JsonValue name && name.TryGetValue(out string? tool)
            ? new Call(tool, p["arguments"])
            : null;
}
