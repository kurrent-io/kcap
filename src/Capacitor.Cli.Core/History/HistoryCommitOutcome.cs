namespace Capacitor.Cli.Core.History;

public enum HistoryCommitOutcome {
    Committed,

    /// <summary>The source was opened again since the checkpoint was read, so another writer has it.</summary>
    Superseded,

    /// <summary>The session's history was disabled and deleted.</summary>
    Disabled,

    /// <summary>An event id the source already recorded came back with other content.</summary>
    Conflict,

    /// <summary>A dispatch on one of the events was already credited to another line.</summary>
    DispatchSpent,
}
