using Capacitor.App.Tests.Unit.ViewModels.Onboarding;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services.Onboarding;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.Services.Onboarding;

/// <summary>The desktop wizard reports each page it shows and which way it moved, how its daemon settled, and the
/// page it closed on, so a drop-off can be placed.</summary>
public class WizardFunnelTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static (TelemetryEdition, int) Finish() => (TelemetryEdition.Cloud, 2);

    /// <summary>The composition reports the start as it builds the wizard; the funnel reports only an end it saw start.</summary>
    TelemetryProbe Opened() {
        var probe = TelemetryProbe.Live("setup", Config.Root);
        probe.Funnel.Started();
        return probe;
    }

    static string Viewed(TelemetryEvent e) =>
        $"{e.Properties["step"]}/{e.Properties["entry"]}/{e.Properties["direction"]}";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Pages_moves_and_a_finished_close_are_reported() {
        var probe  = Opened();
        var daemon = new Subject<WizardDaemonState>();

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel([
                new FakeWizardStep(WizardStepId.SignIn), new FakeWizardStep(WizardStepId.Harnesses), new FakeWizardStep(WizardStepId.Done),
            ]);
            await vm.PendingEnterForTesting;
            using var funnel = WizardFunnel.Attach(vm, probe.Funnel, daemon, Finish);

            await vm.NextCommand.Execute().ToTask();
            await vm.PendingAdvanceForTesting;
            await vm.BackCommand.Execute().ToTask();
            await vm.PendingAdvanceForTesting;
            await vm.NextCommand.Execute().ToTask();
            await vm.PendingAdvanceForTesting;
            await vm.NextCommand.Execute().ToTask();
            await vm.PendingAdvanceForTesting;
            await vm.NextCommand.Execute().ToTask();
        });

        await Assert.That(probe.Captured("setup_step_viewed").Select(Viewed)).IsEquivalentTo([
            "signin/nav/forward", "harnesses/nav/forward", "signin/nav/back", "harnesses/nav/forward", "done/nav/forward",
        ], CollectionOrdering.Matching);
        var finished = probe.Only("setup_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo("success");
        await Assert.That(finished["step"]!.GetValue<string>()).IsEqualTo("done");
        await Assert.That(finished["edition"]!.GetValue<string>()).IsEqualTo("cloud");
        await Assert.That(finished["agents_configured"]!.GetValue<int>()).IsEqualTo(2);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Closing_before_the_last_page_is_cancelled_on_that_page() {
        var probe = Opened();

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel([new FakeWizardStep(WizardStepId.SignIn), new FakeWizardStep(WizardStepId.Done)]);
            await vm.PendingEnterForTesting;
            using var funnel = WizardFunnel.Attach(vm, probe.Funnel, new Subject<WizardDaemonState>(), Finish);

            vm.QuitCommand.Execute().Subscribe();
        });

        var finished = probe.Only("setup_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo("cancelled");
        await Assert.That(finished["step"]!.GetValue<string>()).IsEqualTo("signin");
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_wizard_opening_past_its_first_page_reports_a_restore() {
        var probe = Opened();

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel(
                [new FakeWizardStep(WizardStepId.Edition), new FakeWizardStep(WizardStepId.SignIn), new FakeWizardStep(WizardStepId.Done)],
                startAt: WizardStepId.SignIn);
            await vm.PendingEnterForTesting;
            using var funnel = WizardFunnel.Attach(vm, probe.Funnel, new Subject<WizardDaemonState>(), Finish);

            await vm.NextCommand.Execute().ToTask();
        });

        await Assert.That(probe.Captured("setup_step_viewed").Select(Viewed)).IsEquivalentTo(
            ["signin/restore/forward", "done/nav/forward"], CollectionOrdering.Matching);
    }

    /// <summary>The first satisfied state counts, once.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_daemon_that_comes_up_is_reported_once() {
        var probe  = Opened();
        var daemon = new Subject<WizardDaemonState>();

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel([new FakeWizardStep(WizardStepId.Done)]);
            await vm.PendingEnterForTesting;
            using var funnel = WizardFunnel.Attach(vm, probe.Funnel, daemon, Finish);

            daemon.OnNext(new(false, true, DaemonRow.NotInstalled));
            daemon.OnNext(new(true, false, DaemonRow.Stopped));
            daemon.OnNext(new(true, false, DaemonRow.Stopped));
            await vm.NextCommand.Execute().ToTask();
        });

        var settled = probe.Only("setup_daemon_finished").Properties;
        await Assert.That(settled["result"]!.GetValue<string>()).IsEqualTo("success");
        await Assert.That(settled["already_running"]!.GetValue<bool>()).IsFalse();
        await Assert.That(settled.ContainsKey("error_kind")).IsFalse();
    }

    /// <summary>The enabler can finish after the wizard closes; that still counts, and a daemon that was already
    /// running says so.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_daemon_enabled_after_the_close_is_still_reported(bool alreadyRunning) {
        var probe  = Opened();
        var daemon = new Subject<WizardDaemonState>();

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel([new FakeWizardStep(WizardStepId.Done)]);
            await vm.PendingEnterForTesting;
            var funnel = WizardFunnel.Attach(vm, probe.Funnel, daemon, Finish);
            await vm.NextCommand.Execute().ToTask();
            funnel.Dispose();

            daemon.OnNext(new(true, false, alreadyRunning ? DaemonRow.AlreadyEnabled : DaemonRow.Stopped));
        });

        await Assert.That(probe.Only("setup_daemon_finished").Properties["already_running"]!.GetValue<bool>()).IsEqualTo(alreadyRunning);
    }

    /// <summary>An enabler that ran and is idle and unsatisfied at the close is an error, named by its row; one
    /// still busy is waited out.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(DaemonRow.Stopped, "stopped")]
    [Arguments(DaemonRow.ManualIdentityMismatch, "identity_mismatch")]
    [Arguments(DaemonRow.ManualIdentityMatch, "identity_mismatch")]
    [Arguments(DaemonRow.CliMissing, "cli_missing")]
    public async Task A_daemon_left_unsatisfied_reports_its_row(DaemonRow row, string kind) {
        var probe  = Opened();
        var daemon = new Subject<WizardDaemonState>();

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel([new FakeWizardStep(WizardStepId.SignIn), new FakeWizardStep(WizardStepId.Done)]);
            await vm.PendingEnterForTesting;
            using var funnel = WizardFunnel.Attach(vm, probe.Funnel, daemon, Finish);

            daemon.OnNext(new(false, true, DaemonRow.StatusUnknown));
            vm.QuitCommand.Execute().Subscribe();
            daemon.OnNext(new(false, false, row));
        });

        var settled = probe.Only("setup_daemon_finished").Properties;
        await Assert.That(settled["result"]!.GetValue<string>()).IsEqualTo("error");
        await Assert.That(settled["error_kind"]!.GetValue<string>()).IsEqualTo(kind);
    }

    /// <summary>A wizard closed before its enabler ever ran never reached the daemon.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_daemon_that_never_ran_reports_nothing() {
        var probe  = Opened();
        var daemon = new BehaviorSubject<WizardDaemonState>(new(false, false, DaemonRow.StatusUnknown));

        await AvaloniaSession.DispatchAsync(async () => {
            var vm = new OnboardingViewModel([new FakeWizardStep(WizardStepId.SignIn), new FakeWizardStep(WizardStepId.Done)]);
            await vm.PendingEnterForTesting;
            using var funnel = WizardFunnel.Attach(vm, probe.Funnel, daemon, Finish);

            vm.QuitCommand.Execute().Subscribe();
        });

        await Assert.That(probe.Captured("setup_daemon_finished")).IsEmpty();
        await Assert.That(probe.Captured("setup_finished").Count).IsEqualTo(1);
    }
}
