using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Sqlite.Harness.Cursor;
using Microsoft.Data.Sqlite;

namespace Capacitor.Cli.Sqlite.Tests.Unit.Harness.Cursor;

public class CursorComposerTitleTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string SessionId = "5cdc4fcc-ff9e-4fdc-8d93-cf47ff5a140a";

    [Test]
    public async Task Name_reads_as_a_rename() {
        var title = new CursorComposerTitle(CursorStateDb.Build(Tmp.PathTo("state.vscdb"), SessionId, "Repository project overview"), SessionId).Read();

        await Assert.That(title!.Title).IsEqualTo("Repository project overview");
        await Assert.That(title.Kind).IsEqualTo(HarnessTitleKind.Rename);
    }

    [Test]
    [Arguments("New Agent")]
    [Arguments("")]
    [Arguments(null)]
    public async Task Default_or_blank_name_reads_null(string? name) {
        await Assert.That(new CursorComposerTitle(CursorStateDb.Build(Tmp.PathTo("state.vscdb"), SessionId, name), SessionId).Read()).IsNull();
    }

    [Test]
    public async Task Missing_key_reads_null() {
        var db = CursorStateDb.Build(Tmp.PathTo("state.vscdb"), "ffffffff-ffff-ffff-ffff-ffffffffffff", "Other");

        await Assert.That(new CursorComposerTitle(db, SessionId).Read()).IsNull();
    }

    [Test]
    public async Task Missing_db_reads_null() {
        await Assert.That(new CursorComposerTitle(Tmp.PathTo("absent.vscdb"), SessionId).Read()).IsNull();
    }

    [Test]
    public async Task Does_not_record_change_time() {
        await Assert.That(new CursorComposerTitle(Tmp.PathTo("absent.vscdb"), SessionId).RecordsChangeTime).IsFalse();
    }

    [Test]
    public async Task Reads_while_a_writer_holds_the_file() {
        var db = CursorStateDb.Build(Tmp.PathTo("state.vscdb"), SessionId, "Live");

        await using var writer = new FileStream(db, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        await Assert.That(new CursorComposerTitle(db, SessionId).Read()!.Title).IsEqualTo("Live");
    }

    /// <summary>A database the IDE holds an exclusive lock on reads as null after the short busy timeout, not after
    /// SQLite's 30s default.</summary>
    [Test]
    public async Task A_locked_db_reads_null_promptly() {
        var db = CursorStateDb.Build(Tmp.PathTo("state.vscdb"), SessionId, "Live");
        await using var holder = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        holder.Open();
        await using (var begin = holder.CreateCommand()) {
            begin.CommandText = "BEGIN EXCLUSIVE";
            begin.ExecuteNonQuery();
        }

        var started = TimeProvider.System.GetTimestamp();
        var title   = new CursorComposerTitle(db, SessionId).Read();

        await Assert.That(title).IsNull();
        await Assert.That(TimeProvider.System.GetElapsedTime(started)).IsLessThan(TimeSpan.FromSeconds(10));
    }

    /// <summary>A store its writer closed cleanly has no <c>-wal</c> or <c>-shm</c> beside it. Precondition: the
    /// sidecars are gone before the read, or this pins nothing.</summary>
    [Test]
    public async Task A_wal_store_without_its_sidecars_reads() {
        var db = WalStoreWithoutSidecars(Tmp.PathTo("state.vscdb"));

        await Assert.That(File.Exists($"{db}-shm")).IsFalse();
        await Assert.That(new CursorComposerTitle(db, SessionId).Read()!.Title).IsEqualTo("Closed");
    }

    /// <summary>In a directory nothing may create the sidecars in, e_sqlite3 refuses the open as macOS's own SQLite
    /// refuses it anywhere, and the read falls back to the file alone without creating anything.</summary>
    [Test]
    public async Task A_wal_store_without_its_sidecars_reads_where_none_can_be_created() {
        Skip.Unless(!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess, "needs POSIX permissions and an unprivileged user");
        if (OperatingSystem.IsWindows()) return;

        var dir = Tmp.CreateDir("readonly");
        var db  = WalStoreWithoutSidecars(dir.PathTo("state.vscdb"));

        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            await Assert.That(new CursorComposerTitle(db, SessionId).Read()!.Title).IsEqualTo("Closed");
            await Assert.That(File.Exists($"{db}-shm")).IsFalse();
        } finally {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    static string WalStoreWithoutSidecars(string path) {
        var db = CursorStateDb.Build(path, SessionId, "Closed", wal: true);

        File.Delete($"{db}-wal");
        File.Delete($"{db}-shm");

        return db;
    }
}
