namespace Capacitor.Cli.Sqlite.History;

/// <summary>Where a commit is, for a test that ends the process there.</summary>
enum CommitPoint {
    /// <summary>Every row but the last is written, and nothing is committed.</summary>
    InTransaction,

    /// <summary>The transaction is durable and the writer has not been told.</summary>
    Committed,
}
