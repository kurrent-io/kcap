namespace Capacitor.Cli.Core.History;

/// <summary>What one source needs to continue, as the store last committed it.</summary>
/// <param name="Recording">The random id minted with the session's history; positions in another recording mean nothing
/// here.</param>
/// <param name="Generation">Which opening of the source this is. A later opening takes the source, and a commit made from
/// this checkpoint is then refused.</param>
/// <param name="Version">The source's own stream version, which every commit must still find.</param>
/// <param name="Position">The last position in the session's history that the source's input before the cursor needs, or -1.</param>
/// <param name="StateVersion">The version of <paramref name="State"/>'s entries, or 0 before the first commit.</param>
/// <param name="State">How to read the next line: the projection's continuation after exactly the input before the cursor.</param>
public sealed record SourceCheckpoint(
        Guid Recording, int Generation, int Version, int Position, SourceCursor Cursor, int StateVersion,
        IReadOnlyDictionary<string, string> State, SnapshotCost Cost);
