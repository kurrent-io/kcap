using System.Text.Json;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// <summary>A rollout line's record fields as the server reads them off a raw line; the timestamp is what times the
/// line's events. A rollout carries no harness title, and no Codex line ends a turn.</summary>
public sealed class CodexLineSignals : ILineSignalReader {
    public static readonly CodexLineSignals Instance = new();

    CodexLineSignals() { }

    public LineSignals Read(string line, string sessionId, string? agentId) {
        try {
            using var doc  = JsonDocument.Parse(line);
            var       root = doc.RootElement;

            return root.IsObject
                ? new LineSignals(root.Str("uuid"), root.Str("parentUuid"), root.Str("type"), root.Str("timestamp"), null, false)
                : LineSignals.None;
        } catch (JsonException) {
            return LineSignals.None;
        }
    }
}
