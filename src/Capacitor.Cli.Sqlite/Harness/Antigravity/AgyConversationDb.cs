using Capacitor.Cli.Core.Harness.Antigravity;
using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.Harness.Antigravity;

/// <summary>
/// Reads from an Antigravity conversation's own database what its transcripts leave out: the model a generation ran on
/// (<c>gen_metadata</c>), the text a tool step returned (<c>steps</c>) and the conversation that started it
/// (<c>trajectory_metadata_blob</c>). The database is in WAL mode, and agy
/// removes its <c>-wal</c> and <c>-shm</c> as it exits, which <see cref="SqliteReadOnly"/> reads all the same. Every
/// read is best-effort: a missing, locked or unrecognised database reads as null.
/// </summary>
public static class AgyConversationDb {
    static AgyConversationDb() => SqliteNativeResolver.Register();

    /// <summary>The model id of the newest generation that names one.</summary>
    public static string? LatestModel(string dbPath) =>
        SqliteReadOnly.Read(dbPath, cmd => {
            cmd.CommandText = "SELECT data FROM gen_metadata WHERE data IS NOT NULL ORDER BY idx DESC";

            using var r = cmd.ExecuteReader();
            while (r.Read()) {
                if (AntigravityGenMetadata.ModelId(Blob(r)) is { } model) return model;
            }

            return null;
        });

    /// <summary>The text step <paramref name="stepIndex"/> returned to the model; the index is stream-json's
    /// <c>step_index</c>.</summary>
    public static string? ToolResultText(string dbPath, long stepIndex) =>
        SqliteReadOnly.Read(dbPath, cmd => {
            cmd.CommandText = "SELECT step_payload FROM steps WHERE idx = $idx AND step_payload IS NOT NULL";
            cmd.Parameters.AddWithValue("$idx", stepIndex);

            using var r = cmd.ExecuteReader();

            return r.Read() ? AntigravityStepPayload.ToolResultText(Blob(r)) : null;
        });

    /// <summary>The conversation's place in its tree; null while the database or its metadata row is not there yet.
    /// The database file is named for the conversation.</summary>
    public static AntigravityLineage? Lineage(string dbPath) =>
        SqliteReadOnly.Read(dbPath, cmd => {
            cmd.CommandText = "SELECT data FROM trajectory_metadata_blob WHERE data IS NOT NULL LIMIT 1";

            using var r = cmd.ExecuteReader();

            return r.Read() ? AntigravityLineage.Decode(Blob(r), Path.GetFileNameWithoutExtension(dbPath)) : null;
        });

    static byte[] Blob(SqliteDataReader r) => r.GetValue(0) as byte[] ?? [];
}
