namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// <see cref="AntigravityEngineFactContext"/> as it is saved.
public sealed record AntigravityEngineFactState {
    public const int CurrentVersion = 1;

    public required int         Version      { get; init; }
    public long                 SettledBelow { get; init; }
    public IReadOnlyList<long>? Settled      { get; init; }
}
