namespace Capacitor.Models.Transcripts.Harness.Codex;

/// <see cref="CodexHostedFactContext"/> as it is saved.
public sealed record CodexHostedFactState {
    public const int CurrentVersion = 1;

    public required int              Version { get; init; }
    /// The items seen, by turn and id, and whether each has ended.
    public Dictionary<string, bool>? Items   { get; init; }
}
