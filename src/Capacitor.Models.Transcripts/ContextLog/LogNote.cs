using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

public sealed record LogNote : LogItem {
    /// A <see cref="LogNoteKinds"/> token.
    [JsonPropertyName("note_kind")] public required string NoteKind { get; init; }
    [JsonPropertyName("text")] public required string Text { get; init; }
}
