using System.Diagnostics;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.History;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>The real <c>kcap disable</c>, under a configuration directory that is not the one the history is in.</summary>
public class DisableElsewhereTests {
    const string Session = "c1b2c3d4e5f60718293a4b5c6d7e8f90";

    [TempDir]         public required TempDir         Tmp     { get; init; }
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempHome]        public required TempHome        Home    { get; init; }

    [Test]
    public async Task Disable_deletes_what_a_process_that_has_ended_recorded_under_another_configuration_directory() {
        using var offline    = new RefusingPort();
        using var recorded   = new TempConfigRoot("recorded");
        using var mine       = new TempConfigRoot("mine");
        using var store      = await OfflineSignIn.OpenHistoryAsync(recorded, offline.Url);
        var       transcript = Tmp.CreateFile("t.jsonl", string.Concat(new CodexRollout().NextTurn().Select(line => line + "\n")));

        await using (var watcher = await WatchedProcess.StartAsync(Daemons, recorded, Home, Tmp.PathTo("watchers"), offline.Url, Session, transcript, "codex", history: true)) {
            using var deadline = new CancellationTokenSource(BoundedWait.Deadline);
            while (await CountAsync(store) == 0) await Task.Delay(20, deadline.Token);
            await watcher.KillAsync();
        }

        // One that can't be reached is tried again for as long as this test may take.
        using var server = WireMockServer.Start("http://127.0.0.1:0");
        server.Given(Request.Create()).RespondWith(Response.Create().WithStatusCode(404));

        var psi = KcapProcess.StartInfo(Daemons.Store, mine.Root, "disable", Session, "--no-update-check");
        psi.Environment["HOME"]                  = Home.Path;
        psi.Environment[ProfileOverrides.UrlVar] = server.Url;
        psi.Environment[WatcherPaths.DirEnvVar]  = Tmp.PathTo("other-watchers");

        using var disable = Process.Start(psi)!;
        disable.StandardInput.Close();
        var output = disable.StandardOutput.ReadToEndAsync();
        var errors = disable.StandardError.ReadToEndAsync();

        try {
            await disable.WaitForExitAsync().WithinDeadlineAsync("kcap disable to end");
        } finally {
            if (!disable.HasExited) disable.Kill();
        }

        await Assert.That(await CountAsync(store)).IsEqualTo(0).Because($"{await output}{await errors}");
        await Assert.That(DisabledSessions.IsDisabledByPerson(Session, recorded.Root)).IsTrue();
    }

    static async Task<int> CountAsync(ISessionHistory store) => await store.ReadAsync(Session, 0, CancellationToken.None).CountAsync();
}
