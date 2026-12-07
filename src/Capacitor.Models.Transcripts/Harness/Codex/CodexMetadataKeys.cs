namespace Capacitor.Models.Transcripts.Harness.Codex;

/// The metadata keys a Codex user message's stored event carries beside the common ones, which the server's readers
/// take its turn and content item kinds from.
public static class CodexMetadataKeys {
    public const string TurnId = "$codexTurnId";

    /// Comma-joined; Codex's kind names hold no commas.
    public const string ContentItemKinds = "$codexContentItemKinds";
}
