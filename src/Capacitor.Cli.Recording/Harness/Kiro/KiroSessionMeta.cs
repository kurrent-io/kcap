using System.Globalization;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts.Harness.Kiro;

namespace Capacitor.Cli.Recording.Harness.Kiro;

/// <summary>
/// Minimal reader for a Kiro session's metadata — Kiro CLI's <c>{id}.json</c> or KAS's <c>session.json</c> — and
/// the few fields import needs (cwd, title, model, timestamps). A parse failure must never break discovery
/// (returns null / partial data). A title that is only a Kiro Crew envelope's opening line is no title, nor is the
/// placeholder KAS writes before the first prompt.
/// </summary>
public sealed record KiroSessionMeta(string? Cwd, string? Title, string? Model, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt) {
    const string KasPlaceholderTitle = "New Session";

    public static KiroSessionMeta? TryRead(string jsonPath) {
        try {
            if (!File.Exists(jsonPath)) return null;
            if (JsonNode.Parse(File.ReadAllTextShared(jsonPath)) is not JsonObject root) return null;

            var title = root["title"]?.GetValue<string>();

            return new KiroSessionMeta(
                Cwd:       root["cwd"]?.GetValue<string>() ?? (root["workspacePaths"] as JsonArray)?.FirstOrDefault()?.GetValue<string>(),
                Title:     IsNamed(title) ? title : null,
                Model:     root["session_state"]?["rts_model_state"]?["model_info"]?["model_id"]?.GetValue<string>() ?? root["modelId"]?.GetValue<string>(),
                CreatedAt: ParseTimestamp((root["created_at"] ?? root["createdAt"])?.GetValue<string>()),
                UpdatedAt: ParseTimestamp((root["updated_at"] ?? root["lastModifiedAt"])?.GetValue<string>()));
        } catch {
            return null;
        }
    }

    static bool IsNamed(string? title) =>
        title is not null && title != KasPlaceholderTitle && !KiroCrewPromptEnvelope.IsEnvelopeTitle(title);

    static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts)
            ? ts
            : null;
}
