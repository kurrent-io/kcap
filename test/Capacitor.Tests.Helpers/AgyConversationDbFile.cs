using Microsoft.Data.Sqlite;

namespace Capacitor.Tests.Helpers;

/// <summary>An <c>agy</c> conversation database with its real tables, in WAL mode as agy keeps it. The suite needs a
/// SQLite provider set first, as for <see cref="CursorStateDb"/>.</summary>
public static class AgyConversationDbFile {
    /// <summary>Writes the database and closes it without its <c>-wal</c> and <c>-shm</c> files, as agy's exit leaves
    /// it. macOS's own SQLite keeps them after the last close, so they are deleted here.</summary>
    public static string Build(string path, IReadOnlyList<byte[]> generations, IReadOnlyDictionary<long, byte[]>? steps = null) {
        using (var conn = Open(path)) Insert(conn, generations, steps);
        File.Delete($"{path}-wal");
        File.Delete($"{path}-shm");
        return path;
    }

    /// <summary>Opens a writable connection in WAL mode with the tables created; while it is open the <c>-wal</c> and
    /// <c>-shm</c> files exist, as during a turn.</summary>
    public static SqliteConnection Open(string path) {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();

        using var create = conn.CreateCommand();
        create.CommandText =
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS `steps` (`idx` integer,`step_type` integer NOT NULL DEFAULT 0,`status` integer NOT NULL DEFAULT 0,`step_payload` blob,PRIMARY KEY (`idx`));
            CREATE TABLE IF NOT EXISTS `gen_metadata` (`idx` integer,`data` blob,`size` integer NOT NULL DEFAULT 0,PRIMARY KEY (`idx`));
            CREATE TABLE IF NOT EXISTS `trajectory_metadata_blob` (`id` text DEFAULT "main",`data` blob,PRIMARY KEY (`id`));
            """;
        create.ExecuteNonQuery();

        return conn;
    }

    /// <summary>Writes the database with only its trajectory metadata row, as <see cref="Build"/> leaves it.</summary>
    public static string BuildWithTrajectoryMetadata(string path, byte[] trajectoryMetadata) {
        using (var conn = Open(path)) {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT OR REPLACE INTO trajectory_metadata_blob(id, data) VALUES ('main', $data)";
            insert.Parameters.AddWithValue("$data", trajectoryMetadata);
            insert.ExecuteNonQuery();
        }

        File.Delete($"{path}-wal");
        File.Delete($"{path}-shm");
        return path;
    }

    /// <summary>Appends generations after the ones already there, and writes the given steps.</summary>
    public static void Insert(SqliteConnection conn, IReadOnlyList<byte[]> generations, IReadOnlyDictionary<long, byte[]>? steps = null) {
        foreach (var data in generations) {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO gen_metadata(idx, data) VALUES ((SELECT COALESCE(MAX(idx), -1) + 1 FROM gen_metadata), $data)";
            insert.Parameters.AddWithValue("$data", data);
            insert.ExecuteNonQuery();
        }

        foreach (var (idx, payload) in steps ?? new Dictionary<long, byte[]>()) {
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT OR REPLACE INTO steps(idx, step_type, status, step_payload) VALUES ($idx, 132, 3, $payload)";
            insert.Parameters.AddWithValue("$idx", idx);
            insert.Parameters.AddWithValue("$payload", payload);
            insert.ExecuteNonQuery();
        }
    }
}
