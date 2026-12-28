using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite;

/// <summary>
/// Opens another program's SQLite database read-only and unpooled, so no handle outlives its connection.
/// <para>A database in WAL mode needs its <c>-shm</c> for a read-only open. Without one, e_sqlite3 creates the sidecars
/// beside the database while macOS's own SQLite refuses the open, so a refused open of a WAL database with no
/// sidecars reads the file as immutable instead, as both engines can. That read skips a <c>-wal</c>, so one that can
/// hold commits leaves the open refused: an importer would take the older content for all there is.</para>
/// </summary>
public static class SqliteReadOnly {
    /// <summary>Null when the database is missing, or opening or querying it throws.</summary>
    public static T? Read<T>(string path, Func<SqliteCommand, T?> query) where T : class {
        if (!File.Exists(path)) return null;

        try {
            // The other program holds this database; a lock must not hold up the reader for SQLite's 30s default.
            using var conn = Open(path, timeoutSeconds: 1);
            using var cmd  = conn.CreateCommand();

            return query(cmd);
        } catch {
            return null;
        }
    }

    /// <summary>An open connection the database has answered on. The caller disposes it.</summary>
    /// <param name="timeoutSeconds">How long a command waits on a lock the other program holds.</param>
    public static SqliteConnection Open(string path, int timeoutSeconds) {
        SqliteEngine.Use();

        try {
            return Connect(path, timeoutSeconds);
        } catch (SqliteException) when (IsWholeWithoutSidecars(path)) {
            return Connect($"{new Uri(Path.GetFullPath(path)).AbsoluteUri}?immutable=1", timeoutSeconds);
        }
    }

    static SqliteConnection Connect(string dataSource, int timeoutSeconds) {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource     = dataSource,
            Mode           = SqliteOpenMode.ReadOnly,
            Cache          = SqliteCacheMode.Private,
            Pooling        = false,
            DefaultTimeout = timeoutSeconds,
        }.ToString());

        try {
            conn.Open();

            // Opening touches no page: the refusal comes with the first read.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA schema_version";
            cmd.ExecuteScalar();

            return conn;
        } catch {
            conn.Dispose();

            throw;
        }
    }

    // A database header's write version, at offset 18, is 2 in WAL mode. A database in rollback mode never falls back,
    // so a lock its writer holds is still waited on.
    static bool IsWholeWithoutSidecars(string path) {
        if (File.Exists($"{path}-shm")) return false;

        try {
            if (new FileInfo($"{path}-wal") is { Exists: true, Length: > 0 }) return false;

            Span<byte> header = stackalloc byte[20];
            using var  file   = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length && header[18] == 2;
        } catch (IOException) {
            return false;
        } catch (UnauthorizedAccessException) {
            return false;
        }
    }
}
