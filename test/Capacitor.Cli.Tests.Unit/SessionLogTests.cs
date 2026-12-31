namespace Capacitor.Cli.Tests.Unit;

public sealed class SessionLogTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Two_processes_logging_to_one_file_keep_every_line() {
        var path = Tmp.PathTo("logs", "s.log");

        await using (var first = SessionLog.Open(path))
        await using (var second = SessionLog.Open(path)) {
            await first.WriteLineAsync("first");
            second.WriteLine("second, and longer");
            first.WriteLine("third");
        }

        await Assert.That(await File.ReadAllLinesAsync(path)).IsEquivalentTo(["first", "second, and longer", "third"]);
    }

    /// <summary>Windows refuses the file while a handle that shares only reading is open.</summary>
    [Test]
    public async Task A_log_another_process_will_not_share_does_not_stop_the_caller() {
        var path = Tmp.PathTo("s.log");

        await using var holder = new StreamWriter(path, append: true);
        await using var log    = SessionLog.Open(path);

        await Assert.That(() => log.WriteLine("goes on")).ThrowsNothing();
    }

    [Test]
    public async Task A_log_that_cannot_be_opened_does_not_stop_the_caller() {
        await using var log = SessionLog.Open(Tmp.CreateDir("s.log"));

        await Assert.That(() => log.WriteLine("goes on")).ThrowsNothing();
    }
}
