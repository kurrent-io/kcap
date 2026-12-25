namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// <see cref="KiroFactContext"/> as it is saved.
public sealed record KiroFactState {
    public const int CurrentVersion = 1;

    public required int              Version      { get; init; }
    public DateTimeOffset?           LastPromptAt { get; init; }
    public Dictionary<string, Guid>? Seen         { get; init; }
}
