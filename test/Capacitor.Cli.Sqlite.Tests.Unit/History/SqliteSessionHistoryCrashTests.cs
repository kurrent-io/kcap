using Capacitor.Cli.Core.History;
using Capacitor.Cli.Sqlite.History;
using static Capacitor.Cli.Sqlite.Tests.Unit.History.HistoryCommits;

namespace Capacitor.Cli.Sqlite.Tests.Unit.History;

[ParallelLimiter<SubprocessLimit>]
public class SqliteSessionHistoryCrashTests {
    [TempDir]
    public required TempDir Tmp { get; init; }

    string Database => Tmp.PathTo("store", "history.db");

    [Test]
    public async Task a_writer_killed_before_its_commit_leaves_the_line_to_the_next_one(CancellationToken ct) {
        await KilledWriter.KillAsync(Database, CommitPoint.InTransaction, ct);

        using var history = Store(Database);
        var       next    = (await history.OpenAsync(Root, ct))!;

        await Assert.That(next.Cursor.NextLine).IsEqualTo(1);
        await Assert.That(next.State["next"]).IsEqualTo("1");
        await Assert.That((await history.EventsAsync(Root)).Select(e => e.Text())).IsEquivalentTo(["one"]);

        await history.CommitAsync(Root, next.Through(2, Message(1, "two")), ct);
        await Assert.That((await history.EventsAsync(Root)).Select(e => e.Text())).IsEquivalentTo(["one", "two"]);
    }

    [Test]
    public async Task a_writer_killed_after_its_commit_has_taken_the_line(CancellationToken ct) {
        await KilledWriter.KillAsync(Database, CommitPoint.Committed, ct);

        using var history = Store(Database);
        var       next    = (await history.OpenAsync(Root, ct))!;

        await Assert.That(next.Cursor.NextLine).IsEqualTo(2);
        await Assert.That(next.State["next"]).IsEqualTo("2");
        await Assert.That((await history.EventsAsync(Root)).Select(e => e.Text())).IsEquivalentTo(["one", "two"]);
        await Assert.That(await history.ReadRangesAsync(Root.SessionId, ct).ToListAsync(ct))
            .IsEquivalentTo([new InputRange("root", 0, 1, 0), new InputRange("root", 1, 2, 1)]);
    }
}
