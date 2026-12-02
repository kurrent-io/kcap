using System.Text.Json;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

/// <summary>Captured <c>StreamAgentStateUpdates</c> updates, one per line, unwrapped.</summary>
internal static class EngineFixtures {
    public static IEnumerable<JsonElement> Updates(string fixture) =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Harness", "Antigravity", "Engine", "Fixtures", fixture))
            .Where(line => line.Length > 0)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone());

    /// <summary>The update wrapped the way the stream delivers it.</summary>
    public static JsonElement Frame(JsonElement update) =>
        JsonDocument.Parse($$"""{"update":{{update.GetRawText()}}}""").RootElement.Clone();
}
