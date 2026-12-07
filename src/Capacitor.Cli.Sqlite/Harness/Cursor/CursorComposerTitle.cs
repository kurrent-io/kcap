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
///
/// <para>Opened read-only and unpooled, so no handle outlives a read and holds the IDE's own database open.</para>
///
/// <para>The store is in WAL mode, and a read-only open needs its <c>-shm</c>. Without one, e_sqlite3 creates the
/// sidecars beside the store while macOS's own SQLite refuses the open, so a refused open of a WAL store with no
/// <c>-shm</c> reads the file as immutable instead, as both engines can. A <c>-wal</c> left without its <c>-shm</c>
/// can hold commits that read misses.</para></summary>
public sealed class CursorComposerTitle(string stateDbPath, string dashedSessionId) : IHarnessTitleStore {
    static CursorComposerTitle() => SqliteNativeResolver.Register();

    /// <summary>Null where the IDE keeps no state database.</summary>
    public static CursorComposerTitle? ForTranscript(CursorPaths paths, string transcriptPath) =>
        paths.GlobalStateDb is { } stateDb ? new CursorComposerTitle(stateDb, Path.GetFileNameWithoutExtension(transcriptPath)) : null;

    public bool RecordsChangeTime => false;

    public StoreTitle? Read() {
        if (!File.Exists(stateDbPath)) return null;

        try {
            return ReadName(stateDbPath);
        } catch (SqliteException) when (IsWalWithoutShm(stateDbPath)) {
            return ReadNameOrNull($"{new Uri(Path.GetFullPath(stateDbPath)).AbsoluteUri}?immutable=1");
        } catch {
            return null; // locked / not-a-db / schema drift / malformed record — best-effort
        }
    }

    // A database header's write version, at offset 18, is 2 in WAL mode. A store in rollback mode never falls back,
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

    StoreTitle? ReadNameOrNull(string dataSource) {
        try {
            return ReadName(dataSource);
        } catch {
            return null;
        }
    }

    StoreTitle? ReadName(string dataSource) {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = dataSource,
            Mode       = SqliteOpenMode.ReadOnly,
            Cache      = SqliteCacheMode.Private,
            Pooling    = false,
            // The agent holds this database; a lock must not hold up the recorder for SQLite's 30s default.
            DefaultTimeout = 1,
        }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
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
