namespace Capacitor.Cli.Core.History;

/// <summary>What the store has written of a source's state since it last wrote the whole: it writes the whole again once
/// the changes outgrow it.</summary>
public readonly record struct SnapshotCost(long Snapshot, long Changes);
