using System.Text.Json;
using Capacitor.Models.Transcripts.Harness.Kiro;

namespace Capacitor.Cli.Daemon.Harness.Kiro;

/// <summary>
/// Usage Kiro attaches to a <c>session_info_update</c> under <c>_meta.kiro</c>. Credits are read from the turn's
/// completion only: <c>session_usage</c> restates the session's running total, so adding it would count every
/// earlier turn again.
/// </summary>
internal static class KiroAcpUsage {
    public static double? TurnCredits(JsonElement update) =>
        Meta(update) is { } kiro && kiro.Str("kind") == "turn_completion" ? KiroKasLine.Credits(kiro) : null;

    public static double? ContextPercent(JsonElement update) =>
        Meta(update)?.Obj("contextUsage") is { } usage
     && usage.TryGetProperty("usagePercentage", out var fill) && fill.ValueKind == JsonValueKind.Number
            ? fill.GetDouble()
            : null;

    static JsonElement? Meta(JsonElement update) => update.Obj("_meta")?.Obj("kiro");
}
