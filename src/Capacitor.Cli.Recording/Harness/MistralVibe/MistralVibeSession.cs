namespace Capacitor.Cli.Recording.Harness.MistralVibe;

/// <summary>One folded unified session: its finished transcript lines in history order, the
/// running token total Vibe keeps for it, and the subagents it spawned.</summary>
/// <param name="FinishedTurn">The id of the latest turn, or null while that turn is still running.</param>
/// <param name="Partial">Whether part of the journal could not be read, so entries may be missing.</param>
public sealed record MistralVibeSession(
        IReadOnlyList<string>              Lines,
        MistralVibeTokenUsage?             Usage,
        IReadOnlyList<MistralVibeSubagent> Subagents,
        string?                            FinishedTurn,
        bool                               Partial
    );
