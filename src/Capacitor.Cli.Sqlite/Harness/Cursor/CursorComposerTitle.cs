using System.Text.Json;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Titles;
using Capacitor.Cli.Core.Http;
using Capacitor.Models.Transcripts;
using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.Harness.Cursor;

/// <summary>The Cursor IDE's own name for an agent chat: <c>name</c> in the <c>composerData:&lt;session-id&gt;</c>
/// record of <c>globalStorage/state.vscdb</c>'s <c>cursorDiskKV</c> table, keyed by the same dashed id as the chat's
/// agent transcript. Blank until named; <c>"New Agent"</c> is the unnamed default and reads as no title.
/// The store is in WAL mode, which <see cref="SqliteReadOnly"/> reads whether or not the IDE is running.</summary>
public sealed class CursorComposerTitle(string stateDbPath, string dashedSessionId) : IHarnessTitleStore {
    static CursorComposerTitle() => SqliteNativeResolver.Register();

    /// <summary>Null where the IDE keeps no state database.</summary>
    public static CursorComposerTitle? ForTranscript(CursorPaths paths, string transcriptPath) =>
        paths.GlobalStateDb is { } stateDb ? new CursorComposerTitle(stateDb, Path.GetFileNameWithoutExtension(transcriptPath)) : null;

    public bool RecordsChangeTime => false;

    public StoreTitle? Read() => SqliteReadOnly.Read(stateDbPath, ReadName);

    StoreTitle? ReadName(SqliteCommand cmd) {
        // The column is declared BLOB; the cast reads a text or a blob value alike.
        cmd.CommandText = "SELECT CAST(value AS TEXT) FROM cursorDiskKV WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", $"composerData:{dashedSessionId}");

        if (cmd.ExecuteScalar() is not string json) return null;

        using var doc  = JsonDocument.Parse(json);
        var       name = doc.RootElement.Str("name");

        return string.IsNullOrWhiteSpace(name) || name.Trim() == "New Agent"
            ? null
            : new StoreTitle(name.Trim(), HarnessTitleKind.Rename, null);
    }
}
