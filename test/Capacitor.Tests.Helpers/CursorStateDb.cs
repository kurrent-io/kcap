using Microsoft.Data.Sqlite;

namespace Capacitor.Tests.Helpers;

/// <summary>A Cursor <c>state.vscdb</c> shaped as the IDE writes it: a BLOB-declared <c>cursorDiskKV</c> holding JSON
/// text, one row per composer. The suite needs a SQLite provider set before the first build: <c>kcap</c>'s bundle sets
/// one, and a suite without it calls <c>SqliteEngine.TryUsePlatformLibrary</c> first.</summary>
public static class CursorStateDb {
    /// <summary>Writes the store at <paramref name="path"/>, in WAL mode when <paramref name="wal"/>, with one composer
    /// record named <paramref name="name"/> (none when null).</summary>
    public static string Build(string path, string sessionId, string? name, bool wal = false) {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();

        if (wal) Execute(conn, "PRAGMA journal_mode=WAL");

        Execute(conn, "CREATE TABLE cursorDiskKV (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)");

        using var insert = conn.CreateCommand();
        insert.CommandText = "INSERT INTO cursorDiskKV(key, value) VALUES ($key, $value)";
        insert.Parameters.AddWithValue("$key", $"composerData:{sessionId}");
        insert.Parameters.AddWithValue("$value",
            name is null ? $$"""{"_v":17,"composerId":"{{sessionId}}"}""" : $$"""{"_v":17,"composerId":"{{sessionId}}","name":"{{name}}"}""");
        insert.ExecuteNonQuery();

        return path;
    }

    static void Execute(SqliteConnection conn, string sql) {
        using var command = conn.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
