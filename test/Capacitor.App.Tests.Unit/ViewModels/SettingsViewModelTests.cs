using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.Services.Notifications;
using Capacitor.App.Tests.Unit.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalIpc;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

[NotInParallel("AvaloniaSession")]
public class SettingsViewModelTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    SettingsProfileStore Seed() {
        ConfigMutator.Mutate(Config.Root, c => c with {
            ActiveProfile = "another",
            Profiles = new() {
                ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } },
                ["another"] = new Profile { ServerUrl = "https://another.example", Daemon = new DaemonSettings { MaxAgents = 12 } },
            }
        });
        return new SettingsProfileStore(Config.Root, "work", "https://work.example");
    }

    static SettingsViewModel Make(SettingsProfileStore store, FakeDaemonClientService service, ScriptedLocalControlOps? ops = null,
            Func<string, CancellationToken, Task<bool>>? target = null,
            Func<MutationRequest, CancellationToken, Task<MutationOutcome>>? run = null,
            Func<LifecyclePrompt, CancellationToken, Task<bool>>? confirm = null,
            Func<CancellationToken, Task<bool>>? relaunch = null, bool mac = true,
            Task? startup = null, bool nameOverride = false, bool needsRestart = false,
            Func<MutationRequest, CancellationToken, Task<bool>>? canRetire = null,
            NotificationSettingsService? notificationSettings = null,
            IDesktopNotificationAccess? notificationAccess = null, BackgroundIntelligenceSettingsViewModel? intelligence = null,
            DesktopUsage? usage = null) =>
        new(store, service, ops ?? new ScriptedLocalControlOps(), target ?? ((_, _) => Task.FromResult(false)),
            run ?? ((_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded())),
            confirm ?? ((_, _) => Task.FromResult(true)), relaunch ?? (_ => Task.FromResult(false)), mac,
            startup ?? Task.CompletedTask, canRetire ?? ((_, _) => Task.FromResult(true)), nameOverride, needsRestart,
            notificationSettings: notificationSettings, notificationAccess: notificationAccess, usage: usage) { Intelligence = intelligence };

    static FakeDaemonClientService Connected(int active = 0, bool supportsSettings = true) {
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, supportsSettings ? [SettingsWire.Capability] : []));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: active));
        return service;
    }

    [Test]
    public Task Auto_resume_reads_unset_as_on_and_saves_to_the_attached_profile_only() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        using var vm = Make(store, Connected());
        await Assert.That(vm.AutoResume).IsTrue();

        vm.AutoResume = false;
        await WaitUntilAsync(() => vm.AutoResumeMessage is not null);

        await Assert.That(store.Load().AutoResume).IsFalse();
        await Assert.That(vm.AutoResumeMessage).IsEqualTo("Saved. The daemon reads this when it starts.");
        ConfigMutator.TryLoadPure(AppConfig.GetConfigPath(Config.Root), out var saved);
        await Assert.That(saved.Profiles["another"].Daemon!.AutoResume).IsNull();

        using var reopened = Make(store, Connected());
        await Assert.That(reopened.AutoResume).IsFalse();
    });

    /// <summary>Closing disposes the tab and cancels the CLI child, which could leave the server's new mode
    /// unrecorded, so the window's close guard counts a running mode save as an active operation.</summary>
    [Test]
    public Task Settings_cannot_close_or_edit_the_daemon_while_a_background_intelligence_save_runs() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = new FakeKcapCli();
        var server = new Cli.Core.Setup.Intelligence.IntelligenceSettings("none", null, null, null, true, false, 300, false, []);
        cli.IntelligenceStatusBehavior = () => Task.FromResult<Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome>(
            new Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome.Read(server));
        var applied = new TaskCompletionSource<Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome>();
        cli.IntelligenceBehavior = _ => applied.Task;
        var upgrade = new Capacitor.App.Services.LocalSetup.LocalUpgradeController(() => cli, action => action());
        var search  = new Capacitor.App.Services.LocalSetup.LocalSearchController(() => cli, action => action());
        var tab     = new BackgroundIntelligenceSettingsViewModel(cli, _ => Task.FromResult<string[]>(["claude"]), upgrade, search);
        using var vm = Make(Seed(), Connected(), intelligence: tab);
        await tab.ShownAsync();
        await Assert.That(vm.HasActiveOperation).IsFalse();
        await Assert.That(vm.CanEdit).IsTrue();

        tab.Options.Single(o => o.Token == "claude").IsSelected = true;
        var saving = tab.SaveModeAsync();
        await Assert.That(vm.HasActiveOperation).IsTrue();
        await Assert.That(vm.CanEdit).IsFalse();

        applied.SetResult(new Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Applied(new("local_agent", "claude", null, true, 300, [])));
        await saving;
        await Assert.That(vm.HasActiveOperation).IsFalse();
        await Assert.That(vm.CanEdit).IsTrue();
    });

    /// <summary>A rename can relaunch the app and dispose the tab under a mode save, so while the window's own daemon
    /// operation runs the tab starts nothing, and saves again once it has ended.</summary>
    [Test]
    public Task The_background_intelligence_tab_starts_nothing_while_a_daemon_operation_runs() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = new FakeKcapCli();
        var server = new Cli.Core.Setup.Intelligence.IntelligenceSettings("none", null, null, null, true, false, 300, false, []);
        cli.IntelligenceStatusBehavior = () => Task.FromResult<Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome>(
            new Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome.Read(server));
        var upgrade = new Capacitor.App.Services.LocalSetup.LocalUpgradeController(() => cli, action => action());
        var search  = new Capacitor.App.Services.LocalSetup.LocalSearchController(() => cli, action => action());
        var tab     = new BackgroundIntelligenceSettingsViewModel(cli, _ => Task.FromResult<string[]>(["claude"]), upgrade, search);
        var ops = new ScriptedLocalControlOps();
        var ack = ops.ArmPutSettings();
        var putStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ops.SettingsPutStarted = () => putStarted.TrySetResult();
        using var vm = Make(Seed(), Connected(), ops, intelligence: tab);
        await tab.ShownAsync();
        tab.Options.Single(o => o.Token == "claude").IsSelected = true;
        await Assert.That(tab.CanSaveMode).IsTrue();

        vm.Capacity = 2;
        var saving = vm.SaveCommand.Execute().ToTask();
        await putStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(vm.IsBusy).IsTrue();
        await Assert.That(tab.CanSaveMode).IsFalse();
        await Assert.That(tab.HeldText).IsEqualTo(BackgroundIntelligenceSettingsViewModel.DaemonBusyText);
        await tab.SaveModeAsync();
        await Assert.That(cli.IntelligenceCalls).IsEmpty();

        ack.SetResult(new DaemonSettingsAckDto(true, null, 2));
        await saving;
        await Assert.That(tab.HeldText).IsNull();
        await Assert.That(tab.CanSaveMode).IsTrue();
    });

    [Test]
    public Task Closing_settings_right_after_a_toggle_still_saves_it() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var vm = Make(store, Connected());

        vm.AutoResume = false;
        vm.Dispose();

        await WaitUntilAsync(() => store.Load().AutoResume == false);
        await Assert.That(store.Load().AutoResume).IsFalse();
    });

    [Test]
    public Task Toggling_auto_resume_back_and_forth_saves_the_last_selection() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        using var vm = Make(store, Connected());

        vm.AutoResume = false;
        vm.AutoResume = true;
        vm.AutoResume = false;
        vm.AutoResume = true;
        await WaitUntilAsync(() => vm.AutoResumeMessage is not null);
        await Task.Delay(50);

        await Assert.That(store.Load().AutoResume).IsTrue();
        await Assert.That(vm.AutoResumeMessage).IsEqualTo("Saved. The daemon reads this when it starts.");
    });

    [Test]
    public Task A_managed_capacity_is_not_saved_or_sent_and_shows_the_managed_value() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        Config.Manage("""{"profiles":{"work":{"daemon":{"max_agents":3}}}}""");
        var ops = new ScriptedLocalControlOps();
        using var vm = Make(store, Connected(), ops);

        vm.Capacity = 9;
        await vm.SaveCommand.Execute().ToTask();

        await Assert.That(vm.Message).IsEqualTo("Your organization manages this setting.");
        await Assert.That(vm.Capacity).IsEqualTo(3m);
        await Assert.That(ops.PutSettingsCalls).IsEqualTo(0);
    });

    [Test]
    public Task A_managed_auto_resume_is_not_saved_and_the_toggle_returns() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        Config.Manage("""{"profiles":{"work":{"daemon":{"auto_resume":true}}}}""");
        using var vm = Make(store, Connected());

        vm.AutoResume = false;
        await WaitUntilAsync(() => vm.AutoResumeMessage is not null);

        await Assert.That(vm.AutoResumeMessage).IsEqualTo("Your organization manages this setting.");
        await Assert.That(vm.AutoResume).IsTrue();
    });

    [Test]
    public Task Rename_waits_for_startup_even_when_unreachable() => AvaloniaSession.RunOnUiAsync(async () => {
        var startup = new TaskCompletionSource();
        var service = Connected();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
        using var vm = Make(Seed(), service, startup: startup.Task);
        vm.Name = "renamed";
        vm.Capacity = 8;
        await Assert.That(vm.CanSave).IsTrue();
        await Assert.That(vm.CanRename).IsFalse();
        await Assert.That(vm.RenameHint!).Contains("startup");
        startup.SetResult();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        await Assert.That(vm.CanRename).IsTrue();
    });

    [Test]
    public Task Environment_name_override_blocks_only_rename() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = Make(Seed(), Connected(), nameOverride: true);
        vm.Name = "renamed";
        vm.Capacity = 8;
        await Assert.That(vm.CanRename).IsFalse();
        await Assert.That(vm.CanSave).IsTrue();
        await Assert.That(vm.RenameHint!).Contains("KCAP_DAEMON_NAME");
    });

    [Test]
    public Task A_case_only_service_id_change_does_not_offer_rename() => AvaloniaSession.RunOnUiAsync(async () => {
        var service = Connected();
        service.DaemonName = "Work-Laptop";
        using var vm = Make(Seed(), service);
        vm.Name = "work-laptop";
        await Assert.That(vm.NameError).IsNull();
        await Assert.That(vm.CanRename).IsFalse();
        await Assert.That(vm.RenameHint!).Contains("already uses this service ID");
    });

    [Test]
    public Task Reopening_settings_for_a_retired_graph_requires_restart() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = Make(Seed(), Connected(), needsRestart: true);
        vm.Name = "renamed";
        vm.Capacity = 8;
        await Assert.That(vm.CanRename).IsFalse();
        await Assert.That(vm.CanSave).IsFalse();
        await Assert.That(vm.RenameHint!).Contains("Restart this app");
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task Failed_capability_probe_or_agents_starting_during_it_preserves_the_profile(bool becameBusy) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var service = Connected();
        var runs = 0;
        using var vm = Make(store, service, canRetire: (_, _) => {
            if (becameBusy) service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 1));
            return Task.FromResult(becameBusy);
        }, run: (_, _) => { runs++; return Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()); });
        vm.Name = "renamed";
        await vm.RenameCommand.Execute();
        await Assert.That(store.Load().Name).IsEqualTo("daemon-a");
        await Assert.That(runs).IsEqualTo(0);
        await Assert.That(vm.Message!).Contains(becameBusy ? "idle" : "saved name is unchanged");
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task A_changed_CLI_restores_only_the_name_it_wrote(bool concurrentName) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        using var vm = Make(store, Connected(), run: async (_, ct) => {
            await store.SaveCapacityAsync(9, ct);
            if (concurrentName) await store.SaveNameAsync("concurrent", ct);
            return new MutationOutcome.Failed(30, "cli_unsupported", RecoverySurface.Attention);
        });
        vm.Name = "renamed";
        await vm.RenameCommand.Execute();
        await Assert.That(store.Load().Name).IsEqualTo(concurrentName ? "concurrent" : "daemon-a");
        await Assert.That(store.Load().MaxAgents).IsEqualTo(9);
        await Assert.That(vm.Message!).Contains("cannot rename the daemon");
    });

    /// <summary>The CLI refused before touching either service, so the saved name must not point at
    /// another profile's service and editing stays open.</summary>
    [Test]
    [Arguments("target_occupied", "already installed")]
    [Arguments("target_unknown", "Could not tell")]
    [Arguments("agents_active", "Wait for it to finish")]
    [Arguments("fence_unsupported", "Once the daemon has restarted")]
    [Arguments("fence_unavailable", "couple of minutes")]
    public Task A_refusal_that_changed_nothing_restores_the_name_and_says_so(string reason, string message) =>
        AvaloniaSession.RunOnUiAsync(async () => {
            var store = Seed();
            var relaunches = 0;
            using var vm = Make(store, Connected(),
                run: (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Failed(30, reason, RecoverySurface.Attention)),
                relaunch: _ => { relaunches++; return Task.FromResult(true); });
            vm.Name = "renamed";
            await vm.RenameCommand.Execute();
            await Assert.That(store.Load().Name).IsEqualTo("daemon-a");
            await Assert.That(relaunches).IsEqualTo(0);
            await Assert.That(vm.Message!).Contains(message);
            await Assert.That(vm.Message!).Contains("nothing was changed", StringComparison.OrdinalIgnoreCase);
            await Assert.That(vm.Message!).DoesNotContain("Daemon renamed");
            await Assert.That(vm.CanEdit).IsTrue();
        });

    [Test]
    public Task Editing_gates_commands_without_saving() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        using var vm = Make(store, Connected());
        await Assert.That(vm.CanSave).IsFalse();
        await Assert.That(vm.CanRename).IsFalse();
        vm.Capacity = -1;
        vm.Name = "Bad Name";
        await Assert.That(vm.CanSave).IsFalse();
        await Assert.That(vm.NameError).IsNotNull();
        vm.Capacity = 1.5m;
        await Assert.That(vm.CanSave).IsFalse();
        vm.Capacity = 8;
        vm.Name = "new-name";
        await Assert.That(vm.CanSave).IsTrue();
        await Assert.That(vm.CanRename).IsTrue();
        await Assert.That(store.Load().Name).IsEqualTo("daemon-a");
        await Assert.That(store.Load().MaxAgents).IsEqualTo(5);
    });

    [Test]
    public Task Zero_capacity_is_valid_and_means_unlimited() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        using var vm = Make(store, Connected());
        vm.Capacity = 0;
        await Assert.That(vm.CapacityError).IsNull();
        await Assert.That(vm.CanSave).IsTrue();
    });

    [Test]
    public Task Capacity_is_persisted_before_the_live_ack_and_does_not_save_the_name() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var ops = new ScriptedLocalControlOps();
        var ack = ops.ArmPutSettings();
        var putStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ops.SettingsPutStarted = () => putStarted.TrySetResult();
        using var vm = Make(store, Connected(active: 4), ops);
        vm.Capacity = 2;
        vm.Name = "unsaved-name";
        var saving = vm.SaveCommand.Execute().ToTask();
        await putStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(ops.PutSettingsCalls).IsEqualTo(1);
        await Assert.That(store.Load().MaxAgents).IsEqualTo(2);
        await Assert.That(store.Load().Name).IsEqualTo("daemon-a");
        await Assert.That(vm.IsBusy).IsTrue();
        await Assert.That(vm.CanRename).IsFalse();
        ack.SetResult(new DaemonSettingsAckDto(true, null, 2));
        await saving;
        await Assert.That(vm.Message).IsEqualTo("Saved and applied to the running daemon.");
        await Assert.That(vm.CanSave).IsFalse();
        var other = ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root)).Profiles["another"];
        await Assert.That(other.Daemon!.MaxAgents).IsEqualTo(12);
    });

    [Test]
    [Arguments("offline", "will apply when the daemon starts")]
    [Arguments("old", "Update the daemon")]
    [Arguments("transport", "could not reach")]
    [Arguments("refusal", "Choose another value and save again.")]
    [Arguments("bad-ack", "Restart the daemon to apply it.")]
    public Task Save_reports_degraded_results_honestly(string mode, string message) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var service = Connected(supportsSettings: mode != "old");
        if (mode == "offline") service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
        var ops = new ScriptedLocalControlOps();
        if (mode == "transport") ops.QueuePutSettingsFailure(DaemonSettingsReasons.Transport);
        else ops.QueuePutSettings(mode == "bad-ack", mode == "refusal" ? "invalid_max_agents" : null, 5);
        using var vm = Make(store, service, ops);
        vm.Capacity = 9;
        await vm.SaveCommand.Execute();
        await Assert.That(store.Load().MaxAgents).IsEqualTo(9);
        await Assert.That(vm.Message!).Contains(message);
        await Assert.That(ops.PutSettingsCalls).IsEqualTo(mode is "offline" or "old" ? 0 : 1);
    });

    [Test]
    public Task Profile_repointing_blocks_persistence_and_live_apply() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var ops = new ScriptedLocalControlOps();
        using var vm = Make(store, Connected(), ops);
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new(c.Profiles) {
            ["work"] = c.Profiles["work"] with { ServerUrl = "https://different.example" }
        } });
        vm.Capacity = 8;
        await vm.SaveCommand.Execute();
        await Assert.That(vm.Message!).Contains("profile changed");
        await Assert.That(ops.PutSettingsCalls).IsEqualTo(0);
        await Assert.That(ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root)).Profiles["work"].Daemon!.MaxAgents).IsEqualTo(5);
    });

    [Test]
    public Task Rename_requires_current_idle_evidence_or_an_unreachable_daemon() => AvaloniaSession.RunOnUiAsync(async () => {
        var service = Connected(active: 1);
        using var vm = Make(Seed(), service);
        vm.Name = "renamed";
        await Assert.That(vm.CanRename).IsFalse();
        await Assert.That(vm.RenameHint!).Contains("1 active agents");
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        await Assert.That(vm.CanRename).IsTrue();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
        await Assert.That(vm.CanRename).IsFalse();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
        await Assert.That(vm.CanRename).IsTrue();
    });

    [Test]
    public Task Occupancy_is_a_status_not_a_sentence() => AvaloniaSession.RunOnUiAsync(async () => {
        var service = Connected(active: 2);
        using var vm = Make(Seed(), service);
        await Assert.That(vm.StatusLabel).IsEqualTo("2 / 5");
        await Assert.That(vm.StatusShowsAgents).IsTrue();
        await Assert.That(vm.StatusTip).IsEqualTo("Running as daemon-a.");
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 3, max: 0));
        await Assert.That(vm.StatusLabel).IsEqualTo("3 · unlimited");
        await Assert.That(vm.StatusShowsAgents).IsTrue();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
        await Assert.That(vm.StatusLabel).IsEqualTo("Not running");
        await Assert.That(vm.StatusShowsAgents).IsFalse();
        await Assert.That(vm.StatusTip).Contains("when the daemon starts");
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connecting, null, null));
        await Assert.That(vm.StatusLabel).IsEqualTo("Connecting");
        await Assert.That(vm.StatusShowsAgents).IsFalse();
    });

    /// The Daemon page shows the daemon running apart from its server connection: off its server it is still
    /// running, signed out is named as such, and a daemon the app cannot reach has no server line at all.
    [Test]
    public Task The_daemon_page_reports_the_process_and_the_server_connection_apart() => AvaloniaSession.RunOnUiAsync(async () => {
        var service = Connected();
        using var vm = Make(Seed(), service);
        await Assert.That(vm.DaemonState).IsEqualTo("running · daemon-a");
        await Assert.That(vm.ServerState).IsEqualTo("connected · http://localhost:9999");
        await Assert.That(vm.ServerStateHint).IsNull();

        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(connection: "reconnecting"));
        await Assert.That(vm.DaemonState).IsEqualTo("running · daemon-a");
        await Assert.That(vm.ServerState).IsEqualTo("reconnecting · http://localhost:9999");
        await Assert.That(vm.ServerStateHint!).Contains("keeps retrying");

        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(connection: "disconnected", credential: "signed_out"));
        await Assert.That(vm.ServerState).IsEqualTo("signed out · http://localhost:9999");
        await Assert.That(vm.ServerStateHint!).Contains("Profiles");

        service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));
        await Assert.That(vm.DaemonState).IsEqualTo("not running");
        await Assert.That(vm.DaemonStateHint!).Contains("kcap daemon start");
        await Assert.That(vm.ServerState).IsNull();
    });

    [Test]
    public Task Rename_is_unavailable_off_macOS() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = Make(Seed(), Connected(), mac: false);
        vm.Name = "renamed";
        await Assert.That(vm.CanRename).IsFalse();
        await Assert.That(vm.RenameHint!).Contains("macOS");
    });

    [Test]
    public Task Notification_switches_are_unavailable_without_the_app_lifetime_service() => AvaloniaSession.RunOnUiAsync(async () => {
        using var vm = Make(Seed(), Connected());

        await Assert.That(vm.CanManageNotifications).IsFalse();
        await Assert.That(vm.NotifyOnPermissions).IsTrue();
        await Assert.That(vm.NotifyOnQuestions).IsTrue();
        await Assert.That(vm.NotifyOnIdle).IsTrue();
    });

    [Test]
    public Task Rapid_notification_switches_keep_the_latest_shared_and_persisted_values() => AvaloniaSession.RunOnUiAsync(async () => {
        var path = Config.PathTo("notifications.json");
        using var notifications = new NotificationSettingsService(path);
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications);

        vm.NotifyOnPermissions = false;
        vm.NotifyOnQuestions = false;
        vm.NotifyOnIdle = false;

        await Assert.That(notifications.Current).IsEqualTo(new NotificationPreferences(false, false, false));
        await Assert.That(vm.NotifyOnPermissions).IsFalse();
        await Assert.That(vm.NotifyOnQuestions).IsFalse();
        await Assert.That(vm.NotifyOnIdle).IsFalse();
        await WaitUntilAsync(() => {
            using var current = new NotificationSettingsService(path);
            return current.Current == new NotificationPreferences(false, false, false);
        });
        using var reopened = new NotificationSettingsService(path);
        await Assert.That(reopened.Current).IsEqualTo(new NotificationPreferences(false, false, false));
    });

    [Test]
    public Task Notification_write_failure_is_visible_while_the_live_setting_changes() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.CreateDir("notifications.json").Path);
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications);

        vm.NotifyOnIdle = false;

        await WaitUntilAsync(() => vm.NotificationMessage is not null);
        await Assert.That(notifications.Current).IsEqualTo(new NotificationPreferences(true, true, false));
        await Assert.That(vm.NotificationMessage!).Contains("Could not save");
        await Assert.That(vm.NotificationMessage!).Contains("this run");
    });

    [Test]
    public Task Successful_notification_save_clears_an_earlier_write_failure() => AvaloniaSession.RunOnUiAsync(async () => {
        var blocker = Config.CreateFile("blocked");
        using var notifications = new NotificationSettingsService(Config.PathTo("blocked", "notifications.json"));
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications);

        vm.NotifyOnIdle = false;
        await WaitUntilAsync(() => vm.NotificationMessage is not null);
        File.Delete(blocker);
        vm.NotifyOnQuestions = false;

        await WaitUntilAsync(() => vm.NotificationMessage is null);
        using var reopened = new NotificationSettingsService(Config.PathTo("blocked", "notifications.json"));
        await Assert.That(reopened.Current).IsEqualTo(new NotificationPreferences(true, false, false));
    });

    [Test]
    public Task Disposed_settings_stop_following_shared_notification_changes() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var vm = Make(Seed(), Connected(), notificationSettings: notifications);
        vm.Dispose();

        await notifications.SaveAsync(new NotificationPreferences(false, true, true));

        await Assert.That(vm.NotifyOnPermissions).IsTrue();
    });

    [Test]
    public Task Blocked_notifications_are_explained_and_lead_to_system_settings() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var access = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Denied);
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: access);

        await WaitUntilAsync(() => vm.NotificationAccessText is not null);
        await Assert.That(vm.NotificationAccessText!).Contains("turned off");
        await Assert.That(vm.NotificationAccessAction).IsEqualTo($"Open {SettingsViewModel.SystemSettingsName}");

        await vm.NotificationAccessCommand.Execute();

        await Assert.That(access.SettingsOpened).IsEqualTo(1);
        await Assert.That(access.Requests).IsEqualTo(0);
    });

    [Test]
    [Arguments(true, "if the Focus allows time-sensitive notifications")]
    [Arguments(false, "holds back")]
    public Task Allowed_access_says_how_notifications_fare_in_a_focus(bool timeSensitive, string expected) => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var access = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Allowed) { TimeSensitive = timeSensitive };
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: access);

        await WaitUntilAsync(() => vm.NotificationFocusText is not null);
        await Assert.That(vm.NotificationFocusText!).Contains(expected);
        await Assert.That(vm.NotificationAccessText).IsNull();
    });

    [Test]
    public Task No_focus_note_where_the_platform_has_no_focus_or_access_is_off() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var denied = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Denied) { TimeSensitive = false };
        using var off = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: denied);
        var plain = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Allowed);
        using var noFocus = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: plain);

        await WaitUntilAsync(() => off.NotificationAccessText is not null && plain.Reads > 0);
        await Assert.That(off.NotificationFocusText).IsNull();
        await Assert.That(noFocus.NotificationFocusText).IsNull();
    });

    [Test]
    public Task Undetermined_access_is_requested_from_settings_and_the_notice_clears() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var access = new FakeDesktopNotificationAccess(DesktopNotificationAccess.NotDetermined);
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: access);

        await WaitUntilAsync(() => vm.NotificationAccessText is not null);
        await Assert.That(vm.NotificationAccessAction).IsEqualTo("Allow notifications");

        await vm.NotificationAccessCommand.Execute();

        await Assert.That(access.Requests).IsEqualTo(1);
        await Assert.That(access.SettingsOpened).IsEqualTo(0);
        await Assert.That(vm.NotificationAccessText).IsNull();
        await Assert.That(vm.NotificationAccessAction).IsNull();
    });

    [Test]
    public Task Refreshing_picks_up_access_changed_outside_the_app() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var access = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Denied);
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: access);
        await WaitUntilAsync(() => vm.NotificationAccessText is not null);

        access.Current = DesktopNotificationAccess.Allowed;
        vm.RefreshNotificationAccess();

        await WaitUntilAsync(() => vm.NotificationAccessText is null);
    });

    [Test]
    public Task A_slow_earlier_read_never_overwrites_a_later_one() => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var slow = new TaskCompletionSource<DesktopNotificationAccess>();
        var access = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Allowed) { NextRead = slow.Task };
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications, notificationAccess: access);

        vm.RefreshNotificationAccess();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        await Assert.That(access.Reads).IsEqualTo(2);
        slow.SetResult(DesktopNotificationAccess.Denied);
        await Task.Delay(50);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        await Assert.That(vm.NotificationAccessText).IsNull();
    });

    [Test]
    [Arguments(DesktopNotificationAccess.Unknown)]
    [Arguments(DesktopNotificationAccess.Allowed)]
    public Task Access_that_needs_nothing_from_the_user_shows_no_notice(DesktopNotificationAccess current) => AvaloniaSession.RunOnUiAsync(async () => {
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications,
            notificationAccess: new FakeDesktopNotificationAccess(current));

        vm.RefreshNotificationAccess();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        await Assert.That(vm.NotificationAccessText).IsNull();
        await Assert.That(vm.NotificationAccessAction).IsNull();
    });

    static async Task WaitUntilAsync(Func<bool> ready) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    [Test]
    [Arguments("collision")]
    [Arguments("declined")]
    [Arguments("became-busy")]
    public Task Refused_rename_never_writes_or_enters_the_lane(string mode) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var service = Connected();
        var runs = 0;
        using var vm = Make(store, service, target: (_, _) => Task.FromResult(mode == "collision"),
            confirm: (_, _) => {
                if (mode == "became-busy") service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 1));
                return Task.FromResult(mode != "declined");
            }, run: (_, _) => { runs++; return Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()); });
        vm.Name = "renamed";
        await vm.RenameCommand.Execute();
        await Assert.That(store.Load().Name).IsEqualTo("daemon-a");
        await Assert.That(runs).IsEqualTo(0);
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task Rename_persists_then_replaces_the_old_id_and_relaunches_only_on_confirmed_success(bool bundled) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        MutationRequest? received = null;
        string? persistedAtRun = null;
        var relaunches = 0;
        using var vm = Make(store, Connected(), run: (request, _) => {
            received = request;
            persistedAtRun = store.Load().Name;
            return Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded());
        }, relaunch: _ => { relaunches++; return Task.FromResult(bundled); });
        vm.Name = "renamed";
        await vm.RenameCommand.Execute();
        await Assert.That(persistedAtRun).IsEqualTo("renamed");
        await Assert.That(received!.DaemonName).IsEqualTo("renamed");
        await Assert.That(received.RetireServiceId).IsEqualTo("daemon-a");
        await Assert.That(received.Profile).IsEqualTo("work");
        await Assert.That(received.Verb).IsEqualTo(MutationVerb.Replace);
        await Assert.That(relaunches).IsEqualTo(1);
        await Assert.That(vm.Message!).Contains(bundled ? "Relaunching" : "Restart this app");
        await Assert.That(vm.CanEdit).IsFalse();
    });

    [Test]
    public Task Failed_rename_keeps_the_new_profile_name_and_does_not_relaunch() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var relaunches = 0;
        using var vm = Make(store, Connected(),
            run: (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Failed(30, "foreign_profile", RecoverySurface.Attention)),
            relaunch: _ => { relaunches++; return Task.FromResult(true); });
        vm.Name = "renamed";
        await vm.RenameCommand.Execute();
        await Assert.That(store.Load().Name).IsEqualTo("renamed");
        await Assert.That(relaunches).IsEqualTo(0);
        await Assert.That(vm.Message!).Contains("belongs to another profile");
        await Assert.That(vm.Message!).Contains("uninstall --name daemon-a");
        await Assert.That(vm.CanEdit).IsFalse();
    });

    /// A notification switch whose save fails still applies for the run, but is not reported as a saved setting.
    [Test]
    public Task Notification_change_that_cannot_be_saved_reports_no_setting() => AvaloniaSession.RunOnUiAsync(async () => {
        using var probe = new UsageProbe();
        Config.CreateFile("blocked");
        using var notifications = new NotificationSettingsService(Config.PathTo("blocked", "notifications.json"));
        using var vm = Make(Seed(), Connected(), notificationSettings: notifications, usage: probe.Usage);

        vm.NotifyOnIdle = false;
        await WaitUntilAsync(() => vm.NotificationMessage is not null);

        await Assert.That(probe.Values("settings_changed", "setting")).IsEmpty();
    });

    /// A capacity and a name send the setting alone; the switches send their new state.
    [Test]
    public Task Each_saved_daemon_and_notification_change_reports_its_setting() => AvaloniaSession.RunOnUiAsync(async () => {
        using var probe = new UsageProbe();
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = Make(Seed(), Connected(supportsSettings: false), notificationSettings: notifications, usage: probe.Usage);

        vm.Capacity = 7;
        await vm.SaveCommand.Execute().ToTask();
        vm.AutoResume = false;
        await WaitUntilAsync(() => vm.AutoResumeMessage is not null);
        vm.NotifyOnIdle = false;
        await WaitUntilAsync(() => probe.Values("settings_changed", "setting").Contains("notify_idle"));
        vm.Name = "renamed";
        await vm.RenameCommand.Execute().ToTask();

        await Assert.That(probe.Values("settings_changed", "setting")).IsEquivalentTo(
            ["capacity", "auto_resume", "notify_idle", "daemon_name"], CollectionOrdering.Matching);
        await Assert.That(probe.Values("settings_changed", "value")).IsEquivalentTo(
            [UsageProbe.Absent, "off", "off", UsageProbe.Absent], CollectionOrdering.Matching);
    });
}

