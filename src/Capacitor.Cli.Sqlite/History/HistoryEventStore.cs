using Eventuous.Sqlite;
using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>Eventuous' store with the durability history needs. The package sets write-ahead logging alone, and Apple's
/// build syncs a commit to the drive only at a checkpoint.</summary>
sealed class HistoryEventStore(string connectionString, RawRowSerializer rows, TimeProvider time, long? maxPages)
    : SqliteStore(new SqliteStoreOptions { ConnectionString = connectionString }, rows, rows) {
    // A commit returns once the drive has it. F_FULLFSYNC is what reaches the drive on macOS; elsewhere it changes nothing.
    // Whatever a connection deletes is overwritten, whatever the engine's default: rows a snapshot covers hold session text,
    // and bytes freed without it stay in the file after a disable.
    const string Durable = "PRAGMA synchronous=FULL; PRAGMA fullfsync=ON; PRAGMA checkpoint_fullfsync=ON; PRAGMA secure_delete=ON;";

    // The first to open the store empties its -shm file, which Windows refuses while anything still has it mapped, and a
    // process killed a moment ago can. Measured at up to 112 ms.
    const int TruncateRefused = 1546;
    const int OpenAttempts    = 40;

    static readonly TimeSpan OpenRetryGap = TimeSpan.FromMilliseconds(50);

    protected override async ValueTask<SqliteConnection> OpenConnection(CancellationToken cancellationToken) {
        for (var attempt = 1;; attempt++) {
            // The package's own opening leaves a connection it could not set up open.
            var connection = new SqliteConnection(connectionString);

            try {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                connection.Execute($"PRAGMA journal_mode=WAL; {Durable}");
                if (maxPages is { } pages) connection.Execute($"PRAGMA max_page_count={pages}");

                return connection;
            } catch (SqliteException e) when (e.SqliteExtendedErrorCode == TruncateRefused && attempt < OpenAttempts) {
                await connection.DisposeAsync().ConfigureAwait(false);
            } catch {
                await connection.DisposeAsync().ConfigureAwait(false);

                throw;
            }

            await Task.Delay(OpenRetryGap, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>For what the package has no call for: looking events up by id, and deleting.</summary>
    public ValueTask<SqliteConnection> ConnectAsync(CancellationToken ct) => OpenConnection(ct);
}
