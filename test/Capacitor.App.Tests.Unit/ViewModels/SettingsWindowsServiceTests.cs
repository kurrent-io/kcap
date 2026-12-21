using System.Reactive.Linq;
using Avalonia.Threading;
using Capacitor.App.Tests.Unit.Services;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using TUnit.Core.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// Settings' move of a daemon to the Windows service: shown only while a Scheduled Task supervises a
/// daemon this install's service could take over
[RunOn(OS.Windows)]
[NotInParallel("AvaloniaSession")]
public class SettingsWindowsServiceTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly List<LifecyclePrompt> _prompts = [];
    int _moves;
    SettingsViewModel? _vm;
    bool? _restartNoticeDuringMove;

    static ServiceSnapshot Snapshot(string supervisor, bool installable) =>
        new("daemon-a", true, "running", null, null, 7, 7, false, false, Supervisor: supervisor, WindowsServiceInstallable: installable);

    SettingsViewModel MakeViewModel(ServiceSnapshot? snapshot, MutationOutcome outcome, bool confirm = true, int activeAgents = 0,
            BackgroundIntelligenceSettingsViewModel? intelligence = null, bool? localServerInstalled = null) {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a" } }
        } });
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1", DaemonLifecycleController.ResumeCapability]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: activeAgents));
        return _vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => throw new InvalidOperationException("the move runs through the lifecycle controller"),
            (prompt, _) => { _prompts.Add(prompt); return Task.FromResult(confirm); },
            _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true),
            moveToWindowsService: _ => {
                _moves++;
                _restartNoticeDuringMove = _vm!.LocalServerRestarting;
                return Task.FromResult<MutationOutcome?>(outcome);
            },
            serviceStatus: _ => Task.FromResult(snapshot),
            localServerInstalled: localServerInstalled is { } installed ? () => installed : null) { Intelligence = intelligence };
    }

    static async Task SettleAsync(Func<bool> ready) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
    }

    [Test]
    public Task A_task_supervised_installable_daemon_offers_the_service_and_moves_the_daemon_to_it() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true), new MutationOutcome.Succeeded());
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(_prompts.Single().Kind).IsEqualTo(LifecyclePrompt.KindWindowsService);
        await Assert.That(_moves).IsEqualTo(1);
        await Assert.That(vm.WindowsServiceMessage).IsEqualTo("The daemon now runs under the kcap Windows service.");
        await Assert.That(vm.WindowsServiceOffered).IsFalse();
        await Assert.That(vm.WindowsServiceVisible).IsTrue();
    });

    /// <summary>The move restarts an installed local server for about a minute, so the window says so while the move
    /// runs and stops saying it once the move is over, whatever its outcome.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task A_move_with_a_local_server_installed_shows_the_restart_notice_until_it_finishes(bool succeeds) => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true),
            succeeds ? new MutationOutcome.Succeeded() : new MutationOutcome.Refused("elevation_declined", RecoverySurface.Attention),
            localServerInstalled: true);
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(_restartNoticeDuringMove).IsTrue();
        await Assert.That(vm.LocalServerRestarting).IsFalse();
    });

    [Test]
    [Arguments(false)]
    [Arguments(null)]
    public Task A_move_without_a_local_server_shows_no_restart_notice(bool? localServerInstalled) => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true), new MutationOutcome.Succeeded(),
            localServerInstalled: localServerInstalled);
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(_restartNoticeDuringMove).IsFalse();
    });

    [Test]
    public Task The_confirmation_makes_agent_resume_conditional() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true), new MutationOutcome.Succeeded(), activeAgents: 2);
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(_prompts.Single().Disclosure).IsEqualTo(DaemonLifecycleController.WindowsServiceDisclosure(2, resumes: true));
        await Assert.That(_prompts.Single().Disclosure).Contains("2 running agents resume if auto-resume is on");
    });

    [Test]
    public Task A_declined_administrator_prompt_changes_nothing_and_keeps_the_offer() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true),
            new MutationOutcome.Refused("elevation_declined", RecoverySurface.Attention));
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(vm.WindowsServiceMessage).IsEqualTo("The administrator prompt was declined; nothing changed.");
        await Assert.That(vm.WindowsServiceOffered).IsTrue();
    });

    [Test]
    public Task An_unanswered_prompt_says_so_rather_than_reporting_a_failure() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true), new MutationOutcome.UnconfirmedNoAttach());
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(vm.WindowsServiceMessage).StartsWith("The administrator prompt was not answered in time, so nothing changed.");
        await Assert.That(vm.WindowsServiceOffered).IsTrue();
    });

    [Test]
    public Task Declining_the_confirmation_runs_nothing() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true), new MutationOutcome.Succeeded(), confirm: false);
        await SettleAsync(() => vm.WindowsServiceOffered);

        await vm.WindowsServiceCommand.Execute();

        await Assert.That(_moves).IsEqualTo(0);
    });

    [Test]
    [Arguments("windows_service", true)]
    [Arguments("windows_scheduled_task", false)]
    public Task No_offer_when_the_service_runs_the_daemon_or_cannot(string supervisor, bool installable) => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = MakeViewModel(Snapshot(supervisor, installable), new MutationOutcome.Succeeded());
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();

        await Assert.That(vm.WindowsServiceVisible).IsFalse();
        await Assert.That(vm.WindowsServiceOffered).IsFalse();
    });

    /// <summary>The move stops the Scheduled Task's daemon, which would interrupt a Background intelligence save, so
    /// it cannot run while one does.</summary>
    [Test]
    public Task The_move_waits_for_a_background_intelligence_save() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = new FakeKcapCli();
        var server = new Cli.Core.Setup.Intelligence.IntelligenceSettings("none", null, null, null, true, false, 300, false, []);
        cli.IntelligenceStatusBehavior = () => Task.FromResult<Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome>(
            new Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome.Read(server));
        var applied = new TaskCompletionSource<Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome>();
        cli.IntelligenceBehavior = _ => applied.Task;
        var tab = new BackgroundIntelligenceSettingsViewModel(cli, _ => Task.FromResult<string[]>(["claude"]),
            new Capacitor.App.Services.LocalSetup.LocalUpgradeController(() => cli, action => action()),
            new Capacitor.App.Services.LocalSetup.LocalSearchController(() => cli, action => action()));
        using var vm = MakeViewModel(Snapshot("windows_scheduled_task", installable: true), new MutationOutcome.Succeeded(), intelligence: tab);
        await SettleAsync(() => vm.WindowsServiceOffered);
        await tab.ShownAsync();
        await Assert.That(await vm.WindowsServiceCommand.CanExecute.FirstAsync()).IsTrue();

        tab.Options.Single(o => o.Token == "claude").IsSelected = true;
        var saving = tab.SaveModeAsync();
        await Assert.That(await vm.WindowsServiceCommand.CanExecute.FirstAsync()).IsFalse();

        applied.SetResult(new Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Applied(new("local_agent", "claude", null, true, 300, [])));
        await saving;
        await Assert.That(await vm.WindowsServiceCommand.CanExecute.FirstAsync()).IsTrue();
    });
}
