namespace Capacitor.Cli.Harness.Claude;

/// <summary>A tool call a Claude Code plugin makes itself (a mod's <c>$.mcp.call</c> or <c>$.tool.call</c>). It runs
/// the PreToolUse and PostToolUse hooks at any moment, the agent idle included, but it is not the agent's: Claude writes
/// no transcript row and raises no permission prompt for it. Its payload differs from a model call's only in the id.</summary>
static class ClaudePluginToolCall {
    const string IdPrefix = "toolu_plugin_";

    public static bool Is(string? toolUseId) => toolUseId?.StartsWith(IdPrefix, StringComparison.Ordinal) is true;
}
