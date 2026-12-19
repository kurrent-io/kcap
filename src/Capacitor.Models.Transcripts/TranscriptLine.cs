using System.Text.Json;

namespace Capacitor.Models.Transcripts;

/// Opens one transcript line for the projection that reads it. A line that holds no JSON object is rejected before any
/// context state can move.
static class TranscriptLine {
    public static ProjectionResult Read(string line, Func<JsonElement, ProjectionResult> project) {
        if (string.IsNullOrWhiteSpace(line)) return ProjectionResult.Reject("empty line");

        JsonDocument document;
        try { document = JsonDocument.Parse(line); } catch (JsonException ex) { return ProjectionResult.Reject($"not JSON: {ex.Message}"); }

        using (document)
            return document.RootElement.IsObject ? project(document.RootElement) : ProjectionResult.Reject("not a JSON object");
    }
}
