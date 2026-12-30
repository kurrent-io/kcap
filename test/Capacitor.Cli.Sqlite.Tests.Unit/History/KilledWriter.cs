using System.Diagnostics;
using System.Runtime.CompilerServices;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Sqlite.History;

namespace Capacitor.Cli.Sqlite.Tests.Unit.History;

/// <summary>This test executable started again as a writer that stops inside its second commit and waits to be killed.
/// It runs ahead of the test framework, which would otherwise take over the process.</summary>
static class KilledWriter {
    const string Variable = "KCAP_TEST_KILLED_WRITER";
    const string Reached  = "reached";

    [ModuleInitializer]
    internal static void Run() {
        if (Environment.GetEnvironmentVariable(Variable)?.Split('|', 2) is not [var point, var database]) return;

        var stopAt  = Enum.Parse<CommitPoint>(point);
        var commits = 0;

        var history = HistoryCommits.Store(database, reached => {
            if (reached == CommitPoint.InTransaction) commits++;
            if (commits < 2 || reached != stopAt) return;

            Console.WriteLine(Reached);
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });

        // On this thread alone: another one would wait for this initializer before it could run anything from here. The
        // store's work completes as it is called, and if that ever stops being true the writer gives up.
        WriteAsync(history).Wait(TimeSpan.FromSeconds(30));
        Environment.Exit(1);
    }

    static async Task WriteAsync(ISessionHistory history) {
        var last = (await history.OpenAsync(HistoryCommits.Root, default))!;
        last = (await history.CommitAsync(HistoryCommits.Root, last.Through(1, HistoryCommits.Message(0, "one")), default)).Checkpoint!;
        await history.CommitAsync(HistoryCommits.Root, last.Through(2, HistoryCommits.Message(1, "two")), default);
    }

    /// <summary>Runs the writer on <paramref name="database"/> and kills it at <paramref name="point"/> of its second commit.</summary>
    public static async Task KillAsync(string database, CommitPoint point, CancellationToken ct) {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
        start.Environment[Variable] = $"{point}|{database}";

        using var process = Process.Start(start)!;

        try {
            if (await process.StandardOutput.ReadLineAsync(ct) is not Reached) throw new InvalidOperationException("The writer ended before its second commit");
        } finally {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}
