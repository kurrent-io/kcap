using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Models.Transcripts.Harness.Kiro;

namespace Capacitor.Cli.Daemon.Harness.Kiro;

/// <summary>
/// A hosted Kiro turn's credits and context fill. Kiro's v3 engine puts them on a <c>session_info_update</c>
/// under <c>_meta.kiro</c>; its v2 engine, which the reviewer's trust flags select, on its own
/// <c>_kiro.dev/metadata</c> notification.
/// </summary>
internal static class KiroAcpUsage {
    const string MetadataMethod = "_kiro.dev/metadata";

    /// <summary>Read from the turn's completion only: <c>session_usage</c> restates the session's running
    /// total, so adding it would count every earlier turn again.</summary>
    public static double? TurnCredits(JsonElement update) =>
        Meta(update) is { } kiro && kiro.Str("kind") == "turn_completion" ? Finite(KiroKasLine.Credits(kiro)) : null;

    public static double? ContextPercent(JsonElement update) => Number(Meta(update)?.Obj("contextUsage"), "usagePercentage");

    /// <summary>The v2 engine's turn: it repeats the metadata as the context fills, and only the one that ends
    /// the turn carries <c>meteringUsage</c>.</summary>
    public static IReadOnlyList<AcpEventEnvelope> ReadMetadata(AcpNotification notification) {
        if (notification.Method != MetadataMethod || notification.Params?.Arr("meteringUsage") is not { } metering) return [];

        double? credits = null;
        foreach (var entry in metering.EnumerateArray())
            if (entry.Str("unit") == "credit" && Number(entry, "value") is { } used) credits = (credits ?? 0) + used;

        return Finite(credits) is null
            ? []
            : [new AcpEventEnvelope(
                Kind: AcpEventKind.CreditUsage, Credits: credits,
                ContextUsedPercent: Number(notification.Params, "contextUsagePercentage"))];
    }

    static JsonElement? Meta(JsonElement update) => update.Obj("_meta")?.Obj("kiro");

    static double? Number(JsonElement? element, string name) =>
        element is { } e && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? Finite(value.GetDouble()) : null;

    /// <summary>JSON cannot carry infinity, and an envelope that fails to serialize holds back the session's whole
    /// transcript, not only its usage.</summary>
    static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;
}
