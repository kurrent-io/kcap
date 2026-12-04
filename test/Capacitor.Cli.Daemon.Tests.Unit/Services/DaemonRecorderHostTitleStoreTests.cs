using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Sqlite;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The daemon reads a vendor's SQLite title store through the engine it may load: macOS's own library, which
/// its signature admits, and e_sqlite3 elsewhere. This suite carries no e_sqlite3 bundle, so nothing but the daemon's
/// own choice sets the engine.</summary>
public class DaemonRecorderHostTitleStoreTests {
    const string Session = "5cdc4fcc-ff9e-4fdc-8d93-cf47ff5a140a";

    [TempDir] public required TempDir Home { get; init; }
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    CursorPaths Cursor => new(new UserHome(Home.Path));

    DaemonRecorderHost Host() =>
        new(Config.Root, Cursor, null, GitHookProbe.FileIn(new UserHome(Home.Path)), TimeProvider.System, () => { }, (_, _, _) => { }, _ => { });

    // The stores are written through the engine the daemon chose, the one the reads below go through.
    [Before(Test)]
    public async Task ChooseTheEngine() => await Assert.That(SqliteEngine.TryUsePlatformLibrary(TimeProvider.System)).IsTrue();

    [Test]
    public async Task The_engine_is_the_operating_systems_on_macOS_and_e_sqlite3_elsewhere() =>
        await Assert.That(SQLitePCL.raw.GetNativeLibraryName()).IsEqualTo(OperatingSystem.IsMacOS() ? "sqlite3" : "e_sqlite3");

    // Windows keeps the IDE's store under the real Roaming AppData, which no test home can stand in for.
    [Test, ExcludeOn(OS.Windows)]
    public async Task A_cursor_composer_name_reads_as_a_rename() {
        CursorStateDb.Build(StateDb(), Session, "Named in the IDE");

        var title = Host().OpenSqliteTitleStore("cursor", Transcript())!.Read();

        await Assert.That(title!.Title).IsEqualTo("Named in the IDE");
        await Assert.That(title.Kind).IsEqualTo(HarnessTitleKind.Rename);
    }

    /// <summary>The store as Cursor leaves it when it closes: WAL mode, with no <c>-shm</c> beside it unless its engine
    /// keeps one. macOS's own SQLite refuses a read-only open of that file; e_sqlite3 creates the sidecars.</summary>
    [Test, ExcludeOn(OS.Windows)]
    public async Task A_closed_cursor_store_without_its_sidecars_reads() {
        var db = CursorStateDb.Build(StateDb(), Session, "Closed IDE", wal: true);
        File.Delete($"{db}-wal");
        File.Delete($"{db}-shm");

        await Assert.That(Host().OpenSqliteTitleStore("cursor", Transcript())!.Read()!.Title).IsEqualTo("Closed IDE");
    }

    /// <summary>A WAL store whose sidecars outlived its writer, as Cursor's do on a Mac where it is not running.</summary>
    [Test, ExcludeOn(OS.Windows)]
    public async Task A_closed_cursor_store_with_its_sidecars_reads() {
        var db = CursorStateDb.Build(StateDb(), Session, "Kept sidecars", wal: true);
        // e_sqlite3 removes the sidecars when its writer closes, and its first read-only open puts them back.
        Host().OpenSqliteTitleStore("cursor", Transcript())!.Read();

        await Assert.That(File.Exists($"{db}-shm")).IsTrue();
        await Assert.That(Host().OpenSqliteTitleStore("cursor", Transcript())!.Read()!.Title).IsEqualTo("Kept sidecars");
    }

    [Test]
    public async Task An_antigravity_summary_reads() {
        var paths = new AntigravityPaths(new UserHome(Home.Path), null);
        AntigravitySummaryDb.Build(Home.CreateFile(Path.GetRelativePath(Home.Path, Path.Combine(paths.CliConfigRoot, "conversation_summaries.db"))), "Antigravity name");
        var transcript = Home.CreateFile(Path.GetRelativePath(Home.Path, paths.TranscriptFullPathUnder(paths.CliConfigRoot, AntigravitySummaryDb.ConversationId)));

        await Assert.That(Host().OpenSqliteTitleStore("antigravity", transcript)!.Read()!.Title).IsEqualTo("Antigravity name");
    }

    [Test]
    public async Task A_vendor_without_a_sqlite_store_opens_none() =>
        await Assert.That(Host().OpenSqliteTitleStore("claude", Transcript())).IsNull();

    string StateDb() => Home.CreateFile(Path.GetRelativePath(Home.Path, Cursor.GlobalStateDb!));

    string Transcript() => Home.CreateFile([".cursor", "projects", "Users-me-work", "agent-transcripts", Session, $"{Session}.jsonl"]);
}
