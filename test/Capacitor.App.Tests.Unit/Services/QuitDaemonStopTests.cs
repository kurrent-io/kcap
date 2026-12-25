using Capacitor.App.Services;
using Capacitor.App.Services.Mutation;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Resume;

namespace Capacitor.App.Tests.Unit.Services;

public class QuitDaemonStopTests {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);

    sealed class DaemonProcess {
        public int? Pid { get; set; } = 4242;
        public DaemonPresence Presence() => Pid is null ? DaemonPresence.Gone : DaemonPresence.MayBeRunning;
    }

    sealed class NoObservation : IDaemonObservation {
        public Task<ObservedEvidence?> ObserveAsync(MutationRequest request, CancellationToken ct) => Task.FromResult<ObservedEvidence?>(null);
    }

    DaemonMutationLane Lane(FakeKcapCli? executor = null) =>
        new(Daemons.Store, new FakeLoginShellProbe(), new OutcomeChannel(), () => "/opt/kcap/bin/kcap",
            (_, path) => executor ?? new FakeKcapCli { CliPath = path }, _ => new NoObservation(), TimeProvider.System) {
            Classify = (_, _, _, _, _, _, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
        };

    readonly FakeDaemonClientService _service = new();

    AgentResumeCheck Agents() => new(Daemons.Store, "daemon-a", _service.Status, TimeProvider.System, _service.Snapshots);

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
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", daemon.Presence, Agents(), TimeProvider.System);

        await Assert.That((await stop.StopAsync().WaitAsync(Bounded)).Stopped).IsTrue();
        await Assert.That(cli.DaemonStopCalls).IsEquivalentTo([supervised]);
    }

    /// The stop exits zero even when it overran and marked an agent interrupted.
    [Test]
    public async Task A_stop_reports_the_agents_it_did_not_keep() {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        _service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, []));
        _service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 2));
        var ledger = ResumeLedgerStore.For(Daemons.Store, "daemon-a");
        ledger.Write(ResumeLedgerEntries.For("a0", ResumeState.Running));
        ledger.Write(ResumeLedgerEntries.For("a1", ResumeState.Running));
        var cli = Cli(daemon, "running");
        var end = cli.DaemonStopBehavior;
        cli.DaemonStopBehavior = (supervised, ct) => {
            ledger.Write(ResumeLedgerEntries.For("a0", ResumeState.Resuming));
            ledger.Write(ResumeLedgerEntries.For("a1", ResumeState.Interrupted));
            return end(supervised, ct);
        };
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", daemon.Presence, Agents(), TimeProvider.System);

        var result = await stop.StopAsync().WaitAsync(Bounded);

        await Assert.That(result.Stopped).IsTrue();
        await Assert.That(result.NotResuming.Names.Count).IsEqualTo(1);
        await Assert.That(result.NotResuming.Certain).IsTrue();
    }

    /// Recovery stays held after a stop, or the app would start the daemon again on its way out.
    [Test]
    public async Task Recovery_is_held_from_the_request_and_after_the_stop() {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        var cli = Cli(daemon, "running");
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", daemon.Presence, Agents(), TimeProvider.System);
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
        var stop = new QuitDaemonStop(lane, Cli(daemon, "running", exitCode: 1, ends: processGone), "daemon-a", daemon.Presence, Agents(), TimeProvider.System);

        await Assert.That((await stop.StopAsync().WaitAsync(Bounded)).Stopped).IsFalse();
        await Assert.That(stop.HoldsRecovery).IsFalse();
    }

    [Test]
    public async Task A_stop_that_leaves_the_process_alive_is_not_confirmed() {
        var daemon = new DaemonProcess();
        await using var lane = Lane();
        var stop = new QuitDaemonStop(lane, Cli(daemon, "running", ends: false), "daemon-a", daemon.Presence, Agents(), TimeProvider.System) {
            ExitWait = TimeSpan.FromMilliseconds(300),
        };

        await Assert.That((await stop.StopAsync().WaitAsync(Bounded)).Stopped).IsFalse();
    }

    /// A crashed daemon has no process while launchd waits to start it again, so only its manager can stop it.
    [Test]
    [Arguments("installed", 1)]
    [Arguments("not_installed", 0)]
    public async Task With_no_process_only_an_installed_service_is_stopped(string state, int stops) {
        var daemon = new DaemonProcess { Pid = null };
        await using var lane = Lane();
        var cli = Cli(daemon, state);
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", daemon.Presence, Agents(), TimeProvider.System);

        await Assert.That((await stop.StopAsync().WaitAsync(Bounded)).Stopped).IsTrue();
        await Assert.That(cli.DaemonStopCalls.Count).IsEqualTo(stops);
    }

    /// Its pid file is already gone, so a stop command would report that nothing is running.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_daemon_already_ending_is_waited_for_rather_than_stopped(bool ends) {
        var daemon = new DaemonProcess();
        var reads = 0;
        await using var lane = Lane();
        var cli = Cli(daemon, "not_installed");
        var stop = new QuitDaemonStop(lane, cli, "daemon-a",
            () => ends && ++reads > 2 ? DaemonPresence.Gone : DaemonPresence.Ending, Agents(), TimeProvider.System) {
            ExitWait = ends ? Bounded : TimeSpan.FromMilliseconds(300),
        };

        await Assert.That((await stop.StopAsync().WaitAsync(Bounded)).Stopped).IsEqualTo(ends);
        await Assert.That(cli.DaemonStopCalls).IsEmpty();
    }

    /// The start is queued while the stop runs, as an ensure that began before the quit does.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_start_behind_the_stop_runs_only_when_the_stop_failed(bool stopped) {
        var daemon = new DaemonProcess();
        var executor = new FakeKcapCli();
        await using var lane = Lane(executor);
        var cli = Cli(daemon, "running");
        var release = new TaskCompletionSource<ProcessResult>();
        var stopping = new TaskCompletionSource();
        cli.DaemonStopBehavior = (_, _) => {
            stopping.SetResult();
            return release.Task;
        };
        var stop = new QuitDaemonStop(lane, cli, "daemon-a", daemon.Presence, Agents(), TimeProvider.System);
        var start = new MutationRequest(MutationVerb.StartVerified, "default", "https://cap.example.test", "daemon-a");

        var quitting = stop.StopAsync();
        await stopping.Task.WaitAsync(Bounded);
        var queued = lane.RunAsync(start, CancellationToken.None);
        if (stopped) daemon.Pid = null;
        release.SetResult(new ProcessResult(stopped ? 0 : 1, "", "", false));

        await Assert.That((await quitting.WaitAsync(Bounded)).Stopped).IsEqualTo(stopped);
        if (stopped) {
            await Assert.That(async () => await queued.WaitAsync(Bounded)).Throws<OperationCanceledException>();
            await Assert.That(async () => await lane.RunAsync(start, CancellationToken.None).WaitAsync(Bounded)).Throws<OperationCanceledException>();
        } else {
            await queued.WaitAsync(Bounded);
        }
        await Assert.That(executor.StartVerifiedCallCount).IsEqualTo(stopped ? 0 : 1);
    }
}
