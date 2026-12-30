namespace Capacitor.Models.Transcripts.Harness.OpenCode;

/// <see cref="OpenCodeFactContext"/> as it is saved.
public sealed record OpenCodeFactState {
    public const int CurrentVersion = 1;

    public required int                             Version  { get; init; }
    public Dictionary<string, OpenCodeSentMessage>? Messages { get; init; }
}
