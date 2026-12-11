using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite;

/// <summary>
/// Reads another program's SQLite database read-only and unpooled, so no handle outlives a read and holds it open.
/// <para>A database in WAL mode needs its <c>-shm</c> for a read-only open. Without one, e_sqlite3 creates the sidecars
/// beside the database while macOS's own SQLite refuses the open, so a refused open of a WAL database with no
/// <c>-shm</c> reads the file as immutable instead, as both engines can. A <c>-wal</c> left without its <c>-shm</c>
/// can hold commits that read misses.</para>
/// </summary>
public static class SqliteReadOnly {
    /// <summary>Null when the database is missing, or opening or querying it throws.</summary>
    public static T? Read<T>(string path, Func<SqliteCommand, T?> query) where T : class {
        if (!File.Exists(path)) return null;

        try {
            return Query(path, query);
        } catch (SqliteException) when (IsWalWithoutShm(path)) {
            try {
                return Query($"{new Uri(Path.GetFullPath(path)).AbsoluteUri}?immutable=1", query);
            } catch {
                return null;
            }
        } catch {
            return null;
        }
    }

    static T? Query<T>(string dataSource, Func<SqliteCommand, T?> query) where T : class {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = dataSource,
            Mode       = SqliteOpenMode.ReadOnly,
            Cache      = SqliteCacheMode.Private,
            Pooling    = false,
            // The other program holds this database; a lock must not hold up the reader for SQLite's 30s default.
            DefaultTimeout = 1,
        }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();

        return query(cmd);
    }

    // A database header's write version, at offset 18, is 2 in WAL mode. A database in rollback mode never falls back,
    // so a lock its writer holds is still waited on.
    static bool IsWalWithoutShm(string path) {
        if (File.Exists($"{path}-shm")) return false;

        try {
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
