namespace Capacitor.Cli.Core.History;

/// <summary>Why a source is not being recorded. Its cursor stays where the last commit left it.</summary>
public enum HistoryBlockReason {
    /// <summary>The profile is signed out, or its machine credential is incomplete, so nothing says whose history this is.</summary>
    SignedOut,

    /// <summary>The source was recorded for another account, profile or server.</summary>
    OtherIdentity,

    /// <summary>The source is gone, shorter than the cursor, or holds other bytes before it.</summary>
    SourceChanged,

    SourceUnreadable,

    /// <summary>The saved continuation is damaged.</summary>
    CheckpointUnusable,

    /// <summary>A line's redaction ran out of time and is being retried.</summary>
    RedactionHeld,

    ProjectionFailed,

    /// <summary>A recorded event id came back with other content.</summary>
    EventConflict,

    StorageFull,

    StorageCorrupt,

    /// <summary>The store cannot be opened or written: no SQLite engine, no permission, or another writer held it too long.</summary>
    StorageUnavailable,
}
