using Microsoft.Data.Sqlite;

namespace Capacitor.Tests.Helpers;

/// <summary>Antigravity's <c>conversation_summaries.db</c> with one conversation's title. The suite needs a SQLite
/// provider set first, as for <see cref="CursorStateDb"/>.</summary>
public static class AntigravitySummaryDb {
    public const string ConversationId = "46744763-380c-4d48-b6c9-d89e6feefeb1";

    /// <summary>Writes the database at <paramref name="path"/> with <see cref="ConversationId"/> titled
    /// <paramref name="title"/> (blank when null).</summary>
    public static string Build(string path, string? title) {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();

        using (var create = conn.CreateCommand()) {
            create.CommandText = "CREATE TABLE conversation_summaries (conversation_id TEXT PRIMARY KEY, title TEXT NOT NULL DEFAULT '')";
            create.ExecuteNonQuery();
        }

        using var insert = conn.CreateCommand();
        insert.CommandText = "INSERT INTO conversation_summaries(conversation_id, title) VALUES ($id, $title)";
        insert.Parameters.AddWithValue("$id", ConversationId);
        insert.Parameters.AddWithValue("$title", (object?)title ?? "");
        insert.ExecuteNonQuery();

        return path;
    }
}
