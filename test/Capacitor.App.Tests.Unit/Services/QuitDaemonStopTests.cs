using Capacitor.App.Services;
using Capacitor.App.Services.Mutation;
using Capacitor.Cli.Core;

namespace Capacitor.App.Tests.Unit.Services;

public class QuitDaemonStopTests {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);

    sealed class DaemonProcess {
        public int? Pid { get; set; } = 4242;
    }

    sealed class NoObservation : IDaemonObservation {
        public Task<ObservedEvidence?> ObserveAsync(MutationRequest request, CancellationToken ct) => Task.FromResult<ObservedEvidence?>(null);
    }

    DaemonMutationLane Lane() =>
        new(Daemons.Store, new FakeLoginShellProbe(), new OutcomeChannel(), () => "/opt/kcap/bin/kcap",
            (_, path) => new FakeKcapCli { CliPath = path }, _ => new NoObservation(), TimeProvider.System);

    static FakeKcapCli Cli(DaemonProcess daemon, string state, int exitCode = 0, bool ends = true) => new() {
        StatusBehavior = _ => Task.FromResult<ServiceSnapshot?>(
            new ServiceSnapshot("daemon-a", state != "not_installed", state, null, null, null, daemon.Pid, false, false)),
        DaemonStopBehavior = (_, _) => {
            if (ends) daemon.Pid = null;
            return Task.FromResult(new ProcessResult(exitCode, "", "", false));
        },
    };

    [Test]
    [Arguments("running", true)]
    [Arguments("installed", true)]
    [Arguments("not_installed", false)]
    [Arguments("a_state_this_app_does_not_know", false)]
    public async Task The_daemon_is_stopped_through_whatever_supervises_it(string state, bool supervised) {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        var cli = Cli(daemon, state);
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", () => daemon.Pid, TimeProvider.System);

        await Assert.That(await stop.StopAsync().WaitAsync(Bounded)).IsTrue();
        await Assert.That(cli.DaemonStopCalls).IsEquivalentTo([supervised]);
    }

    /// Recovery stays held after a stop, or the app would start the daemon again on its way out.
    [Test]
    public async Task Recovery_is_held_from_the_request_and_after_the_stop() {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        var cli = Cli(daemon, "running");
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", () => daemon.Pid, TimeProvider.System);
        var heldDuring = false;
        var end = cli.DaemonStopBehavior;
        cli.DaemonStopBehavior = (supervised, ct) => {
            heldDuring = stop.HoldsRecovery;
            return end(supervised, ct);
        };

        await Assert.That(stop.HoldsRecovery).IsFalse();
        await stop.StopAsync().WaitAsync(Bounded);

        await Assert.That(heldDuring).IsTrue();
        await Assert.That(stop.HoldsRecovery).IsTrue();
    }

    /// A refused stop is a failure even with the process gone: its manager may bring it back.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_refused_stop_is_a_failure_and_gives_recovery_back(bool processGone) {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        var stop = new QuitDaemonStop(lane, Cli(daemon, "running", exitCode: 1, ends: processGone), "daemon-a", () => daemon.Pid, TimeProvider.System);

        await Assert.That(await stop.StopAsync().WaitAsync(Bounded)).IsFalse();
        await Assert.That(stop.HoldsRecovery).IsFalse();
    }

    [Test]
    public async Task A_stop_that_leaves_the_process_alive_is_not_confirmed() {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        var stop = new QuitDaemonStop(lane, Cli(daemon, "running", ends: false), "daemon-a", () => daemon.Pid, TimeProvider.System);

        await Assert.That(await stop.StopAsync().WaitAsync(QuitDaemonStop.ExitWait + Bounded)).IsFalse();
    }

    [Test]
    public async Task With_no_daemon_running_there_is_nothing_to_stop() {
        var daemon = new DaemonProcess { Pid = null };
        await using var lane = Lane();
        var cli = Cli(daemon, "installed");
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", () => daemon.Pid, TimeProvider.System);

        await Assert.That(await stop.StopAsync().WaitAsync(Bounded)).IsTrue();
        await Assert.That(cli.DaemonStopCalls).IsEmpty();
    }
}
