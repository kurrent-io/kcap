using Eventuous.Sqlite;
using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>Eventuous' store with the durability history needs. The package sets write-ahead logging and leaves the rest
/// to the engine, and Apple's build syncs a commit to the drive only at a checkpoint.</summary>
sealed class HistoryEventStore(string connectionString, RawRowSerializer rows, long? maxPages)
    : SqliteStore(new SqliteStoreOptions { ConnectionString = connectionString }, rows, rows) {
    // A commit returns once the drive has it. F_FULLFSYNC is what reaches the drive on macOS; elsewhere it changes nothing.
    // Whatever a connection deletes is overwritten, whatever the engine's default: rows a snapshot covers hold session text,
    // and bytes freed without it stay in the file after a disable.
    const string Durable = "PRAGMA synchronous=FULL; PRAGMA fullfsync=ON; PRAGMA checkpoint_fullfsync=ON; PRAGMA secure_delete=ON;";

    protected override async ValueTask<SqliteConnection> OpenConnection(CancellationToken cancellationToken) {
        var connection = await base.OpenConnection(cancellationToken).ConfigureAwait(false);

        try {
            connection.Execute(maxPages is { } pages ? $"{Durable} PRAGMA max_page_count={pages};" : Durable);

            return connection;
        } catch {
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    /// <summary>For what the package has no call for: looking events up by id, and deleting.</summary>
    public ValueTask<SqliteConnection> ConnectAsync(CancellationToken ct) => OpenConnection(ct);
}
