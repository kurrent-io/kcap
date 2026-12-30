using Capacitor.App.Tests.Unit.Services;
using System.Reactive.Concurrency;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.Services.LocalSetup;
using Capacitor.App.Services.Notifications;
using Capacitor.App.Services.Onboarding;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Core.Telemetry;
using NSubstitute;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.Views;

[NotInParallel("AvaloniaSession")]
public class SettingsWindowSmokeTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [Test]
    public Task Sidebar_supports_mouse_keyboard_and_small_window_navigation() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Settle(window);
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            var daemon = window.FindControl<TabItem>("DaemonTab")!;
            var profiles = window.FindControl<TabItem>("ProfilesTab")!;
            var alerts = window.FindControl<TabItem>("NotificationsTab")!;
            await Assert.That(window.CanResize).IsFalse();
            await Assert.That(window.CanMaximize).IsFalse();
            await Assert.That(profiles.IsEffectivelyVisible).IsFalse();
            var card = window.FindControl<Button>("ProfileCard")!;
            await Assert.That(card.IsEffectivelyEnabled).IsFalse();
            await Assert.That(ToolTip.GetShowOnDisabled(card)).IsTrue();
            const string unavailableHint = "Current profile: work\nProfile management is unavailable";
            await Assert.That(ToolTip.GetTip(card) as string).IsEqualTo(unavailableHint);
            await Assert.That(AutomationProperties.GetName(card)).IsEqualTo(unavailableHint);
            var label = card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("profileManageLabel"));
            await Assert.That(label.IsEffectivelyVisible).IsTrue();
            await Assert.That(label.Text).IsEqualTo("Management unavailable");
            Click(window, card);
            await Assert.That(tabs.SelectedItem).IsEqualTo(window.FindControl<TabItem>("PrivacyTab"));
            var daemonPosition = daemon.TranslatePoint(default, window)!.Value;
            var alertsPosition = alerts.TranslatePoint(default, window)!.Value;
            await Assert.That(alertsPosition.X).IsEqualTo(daemonPosition.X);
            await Assert.That(daemonPosition.Y).IsLessThan(alertsPosition.Y);

            Click(window, alerts);
            await Assert.That(tabs.SelectedItem).IsEqualTo(alerts);
            await Assert.That(window.FindControl<ToggleSwitch>("PermissionNotificationsToggle")!.IsEffectivelyVisible).IsTrue();
            alerts.Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            Settle(window);
            await Assert.That(tabs.SelectedItem).IsEqualTo(daemon);

            // A small screen bounds the fixed size, so the content still has to fit a smaller window.
            window.Width = 760;
            window.Height = 520;
            Settle(window);
            Click(window, alerts);
            var toggle = window.FindControl<ToggleSwitch>("IdleNotificationsToggle")!;
            var bottom = toggle.TranslatePoint(new Point(toggle.Bounds.Width, toggle.Bounds.Height), window)!.Value;
            await Assert.That(bottom.X).IsLessThan(window.ClientSize.Width);
            await Assert.That(bottom.Y).IsLessThan(window.ClientSize.Height);
        } finally { window.Close(); }
    });

    [Test]
    public Task Window_binds_edits_status_and_command_gates() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 2));
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true));
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            var name = window.FindControl<TextBox>("NameInput")!;
            var capacity = window.FindControl<NumericUpDown>("CapacityInput")!;
            var save = window.FindControl<Button>("SaveButton")!;
            var rename = window.FindControl<Button>("RenameButton")!;
            await Assert.That(name.Text).IsEqualTo("daemon-a");
            tabs.SelectedItem = window.FindControl<TabItem>("DaemonTab");
            Settle(window);
            await Assert.That(window.FindControl<TabItem>("SearchTab")!.IsVisible).IsFalse();
            Settle(window);
            await Assert.That(capacity.Value).IsEqualTo(5m);
            await Assert.That(capacity.ShowButtonSpinner).IsFalse();
            await Assert.That(save.IsEffectivelyEnabled).IsFalse();
            await Assert.That(window.FindControl<TextBlock>("StatusText")!.Text).IsEqualTo("2 / 5");
            await Assert.That(ToolTip.GetTip(window.FindControl<Border>("StatusChip")!)!.ToString()!).Contains("Running as daemon-a");
            await Assert.That(ToolTip.GetTip(rename)).IsEqualTo(vm.RenameHint);
            await Assert.That(ToolTip.GetShowOnDisabled(rename)).IsTrue();
            await Assert.That(window.FindControl<TextBlock>("StatusCaptionText")!.IsVisible).IsTrue();
            await Assert.That(window.FindControl<TextBlock>("StatusCaptionText")!.Text).IsEqualTo("Agents");
            name.Text = "new-name";
            capacity.Value = 8;
            Dispatcher.UIThread.RunJobs();
            await Assert.That(vm.Name).IsEqualTo("new-name");
            await Assert.That(vm.Capacity).IsEqualTo(8m);
            await Assert.That(save.IsEffectivelyEnabled).IsTrue();
            await Assert.That(rename.IsEffectivelyEnabled).IsFalse();
            service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
            Dispatcher.UIThread.RunJobs();
            await Assert.That(rename.IsEffectivelyEnabled).IsTrue();
            await Assert.That(window.Title).IsEqualTo("kcap — Settings");
            await Assert.That(window.Bounds.Width).IsEqualTo(860d);
            await Assert.That(window.Bounds.Height).IsEqualTo(640d);
            await Assert.That(capacity.Bounds.Height).IsGreaterThan(0d);
            tabs.SelectedItem = window.FindControl<TabItem>("NotificationsTab");
            Dispatcher.UIThread.RunJobs();
            await Assert.That(window.FindControl<ToggleSwitch>("PermissionNotificationsToggle")!.IsEffectivelyEnabled).IsFalse();
            await Assert.That(window.FindControl<ToggleSwitch>("QuestionNotificationsToggle")!.IsEffectivelyEnabled).IsFalse();
            await Assert.That(window.FindControl<ToggleSwitch>("IdleNotificationsToggle")!.IsEffectivelyEnabled).IsFalse();
            tabs.SelectedItem = window.FindControl<TabItem>("DaemonTab");
            Dispatcher.UIThread.RunJobs();
            await Assert.That(name.IsEffectivelyVisible).IsTrue();
        } finally { window.Close(); }
    });

    [Test]
    public Task Profiles_tab_lists_rows_with_a_usage_mark_and_a_menu_for_secondary_actions() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with {
            ActiveProfile = "work",
            Profiles = new() {
                ["work"]  = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } },
                ["other"] = new Profile { ServerUrl = "https://other.example" }
            }
        });
        var tokens = AuthFixtures.NewTokenStore(Config.Root);
        var profiles = new ProfilesSettingsViewModel(Config.Root, tokens,
            new OnboardingGate(Config.Root, tokens, ProfileOverrides.None, NoLocalInstallation.Root, TimeProvider.System), "work",
            (_, _, _) => Task.CompletedTask, (_, _) => Task.FromResult(false));
        await profiles.RefreshAsync();
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 0));
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true),
            profiles: profiles);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            var tab  = window.FindControl<TabItem>("ProfilesTab")!;
            var card = window.FindControl<Button>("ProfileCard")!;
            Settle(window);
            await Assert.That(card.IsEffectivelyEnabled).IsTrue();
            const string manageHint = "Current profile: work\nSelect to manage profiles";
            await Assert.That(ToolTip.GetTip(card) as string).IsEqualTo(manageHint);
            await Assert.That(AutomationProperties.GetName(card)).IsEqualTo(manageHint);
            Click(window, card);
            await Assert.That(tabs.SelectedItem).IsEqualTo(tab);

            // A TabItem's own visual tree is its header only; the selected tab's content is hosted
            // by the TabControl's PART_SelectedContentHost, so the row content is found from tabs.
            await Assert.That(tabs.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "Sign in" && b.IsEffectivelyVisible)).IsTrue();

            var marks = tabs.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Classes.Contains("profileMark") && t.IsEffectivelyVisible)
                .Select(t => t.Text).ToList();
            await Assert.That(string.Join(",", marks)).IsEqualTo("In use");

            var menu = tabs.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("profileMenu") && b.IsEffectivelyVisible);
            await Assert.That(AutomationProperties.GetName(menu)).IsEqualTo("Actions for other");
            Click(window, menu);
            var flyout = (Flyout)menu.Flyout!;
            await Assert.That(flyout.IsOpen).IsTrue();
            var remove = ((Control)flyout.Content!).GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("profileRemove"));
            await Assert.That(remove.IsEffectivelyVisible).IsTrue();
            flyout.Hide();

            var statuses = tabs.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("profileStatus")).Select(t => t.Text).ToList();
            await Assert.That(statuses).Contains("Signed out");
        } finally {
            window.Close();
        }
    });

    [Test]
    public Task Accounts_tab_lists_rows_with_the_default_pill_state_and_menu() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1", "accounts/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        var accounts = new FakeAccountsService();
        accounts.Publish(new AccountsSnapshotDto("host-1", 3, [
            new("a1", "claude", "/u/.claude", "/u/.claude", "home", "recording"),
            new("a2", "claude", "/u/.claude-work", "/u/.claude-work", "work", "recording"),
            new("a3", "codex", "/u/.codex-main", "/u/.codex-main", "main", "installed"),
        ], [new("claude", "/u/.claude", "/u/.claude"), new("codex", "/u/.codex", "/u/.codex")]));
        var requests = new List<MutationRequest>();
        var discoveries = 0;
        var accountsVm = new AccountsSettingsViewModel(accounts,
            (request, _) => { requests.Add(request); return Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()); },
            "daemon-a", "work",
            () => {
                Interlocked.Increment(ref discoveries);
                return [new AccountCandidate(HarnessId.Codex, "/u/.codex-alt", "home directory")];
            },
            _ => Task.FromResult<string?>(null), service.Status);
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true)) {
            Accounts = accountsVm,
        };
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            var tab = window.FindControl<TabItem>("AccountsTab")!;
            await Assert.That(tab.IsVisible).IsTrue();

            tabs.SelectedItem = tab;
            Settle(window);

            var rows = tabs.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "AccountRow").ToList();
            string Label(Control row) => row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "AccountLabel").Text!;
            Border RowOf(string label) => rows.Single(r => Label(r) == label);
            bool HasPill(Control row) => row.GetVisualDescendants().OfType<Border>().Any(b => b is { Name: "AccountDefault", IsEffectivelyVisible: true });
            TextBlock State(Control row) => row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "AccountState");
            Button? Visible(Control row, string kind) =>
                row.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.Name == kind && b.IsEffectivelyVisible);

            await Assert.That(string.Join(",", rows.Select(Label))).IsEqualTo("home,work,main,.codex");
            await Assert.That(HasPill(RowOf("home"))).IsTrue();
            await Assert.That(HasPill(RowOf("work"))).IsFalse();
            await Assert.That(HasPill(RowOf("main"))).IsFalse();
            await Assert.That(HasPill(RowOf(".codex"))).IsTrue();

            var trust = RowOf("main").GetVisualDescendants().OfType<Border>().Single(b => b.Name == "AccountStateNotice");
            await Assert.That(trust.IsEffectivelyVisible).IsTrue();
            await Assert.That(string.Join("|", trust.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)))
                .Contains("Needs approval in Codex|Start Codex once with this account and approve kcap's hooks when it asks.");
            await Assert.That(State(RowOf("main")).IsEffectivelyVisible).IsFalse();
            await Assert.That(State(RowOf("home")).Text).IsEqualTo("Recording");
            await Assert.That(State(RowOf("home")).IsEffectivelyVisible).IsTrue();
            await Assert.That(Visible(RowOf(".codex"), "AccountMenu")).IsNull();
            await Assert.That(Visible(RowOf("home"), "AccountAdd")).IsNull();

            var menuButton = Visible(RowOf("work"), "AccountMenu")!;
            await Assert.That(AutomationProperties.GetName(menuButton)).IsEqualTo("Actions for work");
            var menu = (Flyout)menuButton.Flyout!;
            menuButton.BringIntoView();
            Click(window, menuButton);
            await Assert.That(menu.IsOpen).IsTrue();
            var items = ((Control)menu.Content!).GetVisualDescendants().OfType<Button>().ToList();
            await Assert.That(string.Join(",", items.Select(b => b.Content))).IsEqualTo("Refresh,Rename,Reconnect,Remove");
            MainWindowSmokeTests.ClickFlyoutButton(items[1]);
            Settle(window);
            await Assert.That(menu.IsOpen).IsFalse();
            await Assert.That(accountsVm.Renaming!.Id).IsEqualTo("a2");
            var field = RowOf("work").GetVisualDescendants().OfType<TextBox>().Single(t => t.IsEffectivelyVisible);
            await Assert.That(field.IsEffectivelyVisible).IsTrue();
            await Assert.That(field.Text).IsEqualTo("work");

            var add = Visible(RowOf(".codex"), "AccountAdd")!;
            add.BringIntoView();
            Click(window, add);
            await WaitUntilAsync(() => requests.Count == 1);
            await Assert.That(requests[0].Verb).IsEqualTo(MutationVerb.AccountAdd);
            await Assert.That(requests[0].Account).IsEqualTo(new AccountArgs("codex", "/u/.codex", null, null));

            var addAccount = tabs.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AddAccountButton");
            addAccount.BringIntoView();
            Click(window, addAccount);
            var addMenu = (Flyout)addAccount.Flyout!;
            await Assert.That(addMenu.IsOpen).IsTrue();
            await WaitUntilAsync(() => ((Control)addMenu.Content!).GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "/u/.codex-alt"));
            var texts = ((Control)addMenu.Content!).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            await Assert.That(texts).Contains("Codex");
            await Assert.That(texts).Contains("Choose a Claude Code folder…");
            await Assert.That(texts).Contains("Choose a Codex folder…");
            await Assert.That(discoveries).IsEqualTo(1);
            var candidate = ((Control)addMenu.Content!).GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == "/u/.codex-alt").FindAncestorOfType<Button>()!;
            MainWindowSmokeTests.ClickFlyoutButton(candidate);
            await WaitUntilAsync(() => requests.Count == 2);
            await Assert.That(addMenu.IsOpen).IsFalse();
            await Assert.That(requests[1].Account).IsEqualTo(new AccountArgs("codex", "/u/.codex-alt", null, null));
        } finally { window.Close(); }
    });

    [Test]
    public Task A_row_without_a_usage_projection_draws_no_blocked_pill() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1", "accounts/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        var accounts = new FakeAccountsService();
        accounts.Publish(new AccountsSnapshotDto("host-1", 3, [
            new("a2", "claude", "/u/.claude-work", "/u/.claude-work", "work", "recording"),
        ], [new("claude", "/u/.claude", "/u/.claude")]));
        var requests = new List<MutationRequest>();
        var accountsVm = new AccountsSettingsViewModel(accounts,
            (request, _) => { requests.Add(request); return Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()); },
            "daemon-a", "work", () => [], _ => Task.FromResult<string?>(null), service.Status);
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true)) {
            Accounts = accountsVm,
        };
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            tabs.SelectedItem = window.FindControl<TabItem>("AccountsTab")!;
            Settle(window);

            var pills = tabs.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "AccountBlocked").ToArray();
            await Assert.That(pills).IsNotEmpty();
            await Assert.That(pills.Any(b => b.IsEffectivelyVisible)).IsFalse();
        } finally {
            window.Close();
        }
    });

    /// An account no session has reported limits for says so and what brings the first reading; a row
    /// whose banner already says sessions are not recorded keeps only the heading.
    [Test]
    public Task An_account_without_a_reading_explains_when_its_limits_appear() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1", "accounts/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        var accounts = new FakeAccountsService();
        accounts.Publish(new AccountsSnapshotDto("host-1", 3, [
            new("a1", "claude", "/u/.claude", "/u/.claude", "home", "recording"),
            new("a2", "claude", "/u/.claude-work", "/u/.claude-work", "work", RecordingStates.Token(RecordingState.NotWired)),
        ], []));
        var accountsVm = new AccountsSettingsViewModel(accounts,
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            "daemon-a", "work", () => [], _ => Task.FromResult<string?>(null), service.Status,
            usageClock: new BehaviorSubject<DateTimeOffset>(DateTimeOffset.UtcNow));
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true)) {
            Accounts = accountsVm,
        };
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            tabs.SelectedItem = window.FindControl<TabItem>("AccountsTab")!;
            Settle(window);

            string[] Texts(string label) {
                var row = tabs.GetVisualDescendants().OfType<ContentPresenter>()
                    .First(p => p.DataContext is AccountSettingsRow r && r.Label == label);
                return row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
                    .Select(t => t.Text!).ToArray();
            }
            var recording = Texts("home");
            await Assert.That(recording).Contains(AccountUsage.NoReadingTitle);
            await Assert.That(recording).Contains(AccountUsage.NoReadingDetail);
            await Assert.That(recording).DoesNotContain(AccountUsage.NoReading);
            var unwired = Texts("work");
            await Assert.That(unwired).Contains(AccountUsage.NoReadingTitle);
            await Assert.That(unwired).DoesNotContain(AccountUsage.NoReadingDetail);
        } finally {
            window.Close();
        }
    });

    [Test]
    public Task Refresh_in_the_row_menu_runs_the_refresh_command() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1", "accounts/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        var accounts = new FakeAccountsService();
        accounts.Publish(new AccountsSnapshotDto("host-1", 3, [
            new("a2", "claude", "/u/.claude-work", "/u/.claude-work", "work", "recording"),
        ], [new("claude", "/u/.claude", "/u/.claude")]));
        var requests = new List<MutationRequest>();
        var accountsVm = new AccountsSettingsViewModel(accounts,
            (request, _) => { requests.Add(request); return Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()); },
            "daemon-a", "work", () => [], _ => Task.FromResult<string?>(null), service.Status);
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true)) {
            Accounts = accountsVm,
        };
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            tabs.SelectedItem = window.FindControl<TabItem>("AccountsTab")!;
            Settle(window);

            var menuButton = tabs.GetVisualDescendants().OfType<Button>().Single(b => b is { Name: "AccountMenu", IsEffectivelyVisible: true });
            menuButton.BringIntoView();
            Click(window, menuButton);
            var menu = (Flyout)menuButton.Flyout!;
            await Assert.That(menu.IsOpen).IsTrue();
            var refresh = ((Control)menu.Content!).GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Refresh");
            MainWindowSmokeTests.ClickFlyoutButton(refresh);
            await WaitUntilAsync(() => requests.Count == 1);
            await Assert.That(requests[0].Verb).IsEqualTo(MutationVerb.AccountRefresh);
            await Assert.That(requests[0].Account).IsEqualTo(new AccountArgs(null, null, "a2", null));
        } finally { window.Close(); }
    });

    [Test]
    public Task Notification_toggle_can_be_dragged_without_crashing() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            window.FindControl<TabControl>("SettingsTabs")!.SelectedItem = window.FindControl<TabItem>("NotificationsTab");
            Settle(window);
            var permissions = window.FindControl<ToggleSwitch>("PermissionNotificationsToggle")!;

            Drag(window, permissions, permissions.Bounds.Width - 9, -24);

            await WaitUntilAsync(() => !notifications.Current.Permissions);
            await Assert.That(permissions.IsChecked).IsFalse();
        } finally { window.Close(); }
    });

    [Test]
    public Task Notification_tab_switches_apply_and_survive_reopening() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var path = Config.PathTo("notifications.json");
        using var notifications = new NotificationSettingsService(path);

        using (var vm = MakeViewModel(notifications)) {
            var window = new SettingsWindow { DataContext = vm };
            try {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var tabs = window.FindControl<TabControl>("SettingsTabs")!;
                tabs.SelectedItem = window.FindControl<TabItem>("NotificationsTab");
                Dispatcher.UIThread.RunJobs();
                var permissions = window.FindControl<ToggleSwitch>("PermissionNotificationsToggle")!;
                var questions = window.FindControl<ToggleSwitch>("QuestionNotificationsToggle")!;
                var idle = window.FindControl<ToggleSwitch>("IdleNotificationsToggle")!;
                await Assert.That(permissions.IsEffectivelyVisible).IsTrue();
                await Assert.That(permissions.IsEffectivelyEnabled).IsTrue();
                Click(window, permissions);
                questions.Focus(NavigationMethod.Tab);
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Settle(window);
                await Assert.That(questions.Classes.Contains(":focus-visible")).IsTrue();
                var focusedTrack = questions.GetVisualDescendants().OfType<Border>()
                    .Single(x => x.Name == "SwitchTrack");
                await Assert.That(focusedTrack.BorderThickness.Left).IsEqualTo(2d);
                Click(window, idle);
                await WaitUntilAsync(() => notifications.Current == new NotificationPreferences(false, false, false));
            } finally { window.Close(); }
        }

        await WaitUntilAsync(() => {
            using var saved = new NotificationSettingsService(path);
            return saved.Current == new NotificationPreferences(false, false, false);
        });

        using (var reopenedVm = MakeViewModel(notifications)) {
            var reopened = new SettingsWindow { DataContext = reopenedVm };
            try {
                reopened.Show();
                Dispatcher.UIThread.RunJobs();
                reopened.FindControl<TabControl>("SettingsTabs")!.SelectedItem = reopened.FindControl<TabItem>("NotificationsTab");
                Dispatcher.UIThread.RunJobs();
                await Assert.That(reopened.FindControl<ToggleSwitch>("PermissionNotificationsToggle")!.IsChecked).IsFalse();
                await Assert.That(reopened.FindControl<ToggleSwitch>("QuestionNotificationsToggle")!.IsChecked).IsFalse();
                await Assert.That(reopened.FindControl<ToggleSwitch>("IdleNotificationsToggle")!.IsChecked).IsFalse();
            } finally { reopened.Close(); }
        }
    });

    [Test]
    public Task Blocked_notifications_show_a_notice_whose_button_opens_system_settings() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        var access = new FakeDesktopNotificationAccess(DesktopNotificationAccess.Denied);
        using var vm = MakeViewModel(notifications, access);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            window.FindControl<TabControl>("SettingsTabs")!.SelectedItem = window.FindControl<TabItem>("NotificationsTab");
            Settle(window);
            var notice = window.FindControl<Border>("NotificationAccessNotice")!;
            var button = window.FindControl<Button>("NotificationAccessButton")!;
            await WaitUntilAsync(() => notice.IsEffectivelyVisible);
            await Assert.That(button.Content).IsEqualTo($"Open {SettingsViewModel.SystemSettingsName}");

            Click(window, button);

            await WaitUntilAsync(() => access.SettingsOpened == 1);
            access.Current = DesktopNotificationAccess.Allowed;
            vm.RefreshNotificationAccess();
            await WaitUntilAsync(() => !notice.IsEffectivelyVisible);
        } finally { window.Close(); }
    });

    [Test]
    public Task Capture_page_saves_edited_visibility_and_scope_through_the_view() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications);
        var window = new SettingsWindow { DataContext = vm, Width = 760, Height = 520 };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("PrivacyTab")!);
            var view = window.GetVisualDescendants().OfType<CaptureSettingsView>().Single();
            var visibility = view.FindControl<ListBox>("VisibilityInput")!;
            visibility.SelectedValue = "private";
            var repos = view.FindControl<TextBox>("AllowedReposInput")!;
            repos.Text = "team/project";
            Settle(window);
            await Assert.That(vm.Capture.Visibility).IsEqualTo("private");
            await Assert.That(vm.Capture.AllowedRepos).IsEqualTo("team/project");
            var save = view.FindControl<Button>("SaveCaptureButton")!;
            save.BringIntoView();
            Settle(window);
            Click(window, save);
            await WaitUntilAsync(() => vm.Capture is { Busy: false, Saved: true });
            var saved = new SettingsProfileStore(Config.Root, "work", "https://work.example").LoadProfile();
            await Assert.That(saved.DefaultVisibility).IsEqualTo("private");
            await Assert.That(saved.AllowedRepos).IsEquivalentTo(new[] { "team/project" });
        } finally { window.Close(); }
    });

    [Test]
    public Task Harness_page_routes_connect_and_rescan_buttons_and_blocks_rename_during_setup() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        var cli = Substitute.For<IKcapCli>();
        var completion = new TaskCompletionSource<ProcessResult>();
        cli.PluginInstallAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(completion.Task);
        var scans = 0;
        var wired = false;
        cli.PluginRemoveAsync("--codex", Arg.Any<CancellationToken>()).Returns(_ => {
            wired = false;
            return new ProcessResult(0, "", "", false);
        });
        var harnesses = new HarnessesSettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"), cli, _ => {
            scans++;
            return Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> {
                [HarnessId.Codex] = new(true, false)
            });
        }, isWired: _ => wired);
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, harnesses: harnesses);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("HarnessesTab")!);
            var view = window.GetVisualDescendants().OfType<HarnessesSettingsView>().Single();
            Click(window, view.FindControl<Button>("RescanHarnessesButton")!);
            await WaitUntilAsync(() => harnesses.Rows.Count == 1 && !harnesses.Scanning);
            Settle(window);
            var connect = view.GetVisualDescendants().OfType<CheckBox>().Single(c => c.IsEffectivelyVisible);
            Click(window, connect);
            await Assert.That(harnesses.Busy).IsTrue();
            await Assert.That(vm.CanEdit).IsFalse();
            await Assert.That(view.FindControl<Button>("RescanHarnessesButton")!.IsEffectivelyEnabled).IsFalse();
            wired = true;
            completion.SetResult(new ProcessResult(0, "", "", false));
            await WaitUntilAsync(() => !harnesses.Busy);
            await Assert.That(harnesses.Rows[0].Message!).Contains("Setup completed");
            Settle(window);
            await Assert.That(connect.IsChecked).IsTrue();
            connect.Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await WaitUntilAsync(() => !harnesses.Busy);
            Settle(window);
            await Assert.That(connect.IsChecked).IsFalse();
            await Assert.That(harnesses.Rows[0].Message!).Contains("Disconnected");
            Click(window, view.FindControl<Button>("RescanHarnessesButton")!);
            await WaitUntilAsync(() => scans == 2);
        } finally { completion.TrySetResult(new ProcessResult(1, "", "canceled", false)); window.Close(); }
    });

    [Test]
    public Task Failed_harness_disconnect_restores_the_checked_state_for_retry() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        var cli = Substitute.For<IKcapCli>();
        cli.PluginRemoveAsync("--codex", Arg.Any<CancellationToken>()).Returns(new ProcessResult(1, "", "Could not remove hooks", false));
        var harnesses = new HarnessesSettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> {
                [HarnessId.Codex] = new(true, true)
            }), isWired: _ => true);
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, harnesses: harnesses);
        await harnesses.RescanAsync();
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("HarnessesTab")!);
            var checkbox = window.GetVisualDescendants().OfType<CheckBox>().Single(c => c.IsEffectivelyVisible);
            Click(window, checkbox);
            await WaitUntilAsync(() => !harnesses.Busy);
            Settle(window);
            await Assert.That(checkbox.IsChecked).IsTrue();
            await Assert.That(checkbox.IsEffectivelyEnabled).IsTrue();
            await Assert.That(harnesses.Rows[0].Details).IsEqualTo("Could not remove hooks");
        } finally { window.Close(); }
    });

    [Test]
    [Arguments(true, "restore a working copy")]
    [Arguments(false, "Restart the app")]
    public Task Failed_grok_bot_save_restores_the_checkbox_and_explains_how_to_recover(bool malformed, string nextStep) => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        var harnesses = new HarnessesSettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"), Substitute.For<IKcapCli>(),
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent>()),
            grokBotFound: () => true);
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, harnesses: harnesses);
        await harnesses.RescanAsync();
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("HarnessesTab")!);
            var view = window.GetVisualDescendants().OfType<HarnessesSettingsView>().Single();
            var checkbox = view.FindControl<CheckBox>("GrokBotRecordCheck")!;
            if (malformed)
                await File.WriteAllTextAsync(AppConfig.GetConfigPath(Config.Root), "{not json");
            else
                ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() });
            Click(window, checkbox);
            await WaitUntilAsync(() => harnesses is { Busy: false, GrokBotMessage: not null });
            Settle(window);
            await Assert.That(harnesses.GrokBotMessage!).Contains(nextStep);
            await Assert.That(checkbox.IsChecked).IsFalse();
        } finally { window.Close(); }
    });

    [Test]
    public Task Failed_harness_reinstall_shows_tools_as_unverified_in_the_view() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        var wired = true;
        var cli = Substitute.For<IKcapCli>();
        cli.PluginRemoveAsync("--cursor", Arg.Any<CancellationToken>()).Returns(_ => {
            wired = false;
            return new ProcessResult(0, "", "", false);
        });
        cli.PluginInstallAsync("--cursor", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new ProcessResult(1, "", "reinstall failed", false));
        var harnesses = new HarnessesSettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> {
                [HarnessId.Cursor] = new(false, true)
            }), isWired: _ => wired);
        await harnesses.RescanAsync();
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, harnesses: harnesses);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("HarnessesTab")!);
            var view = window.GetVisualDescendants().OfType<HarnessesSettingsView>().Single();
            var tools = view.GetVisualDescendants().OfType<CheckBox>()
                .Single(c => AutomationProperties.GetName(c) == "Agent tools for Cursor/Grok Build");
            await Assert.That(tools.IsChecked).IsTrue();

            Click(window, tools);
            await WaitUntilAsync(() => !harnesses.Busy);
            Settle(window);

            await Assert.That(tools.IsChecked).IsNull();
            await Assert.That(view.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t is { IsEffectivelyVisible: true, Text: "Setup unverified" })).IsTrue();
        } finally { window.Close(); }
    });

    [Test]
    [Arguments("project", true)]
    [Arguments("org_public", false)]
    public Task Capture_options_refresh_selects_what_the_saved_audience_means_on_the_server(string savedVisibility, bool supported) => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", DefaultVisibility = savedVisibility }
        } });
        var store = new SettingsProfileStore(Config.Root, "work", "https://work.example");
        var reply = new TaskCompletionSource<VisibilityOptionsRead?>();
        var capture = new CaptureSettingsViewModel(store, visibilityOptions: _ => reply.Task);
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, capture: capture);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Settle(window);
            var choices = window.GetVisualDescendants().OfType<CaptureSettingsView>().Single().FindControl<ListBox>("VisibilityInput")!;
            await Assert.That(choices.SelectedValue).IsEqualTo(savedVisibility);
            var refresh = capture.RefreshVisibilityOptionsAsync();
            reply.SetResult(new(new() {
                Options = [new() { Key = "private", Label = "Only me" }, new() { Key = "project", Label = "My projects" }],
                DefaultVisibility = "private",
            }, null));
            await refresh;
            Settle(window);

            // With no organization stop, org_public reaches the project readers, so both select "project".
            await Assert.That(capture.Visibility).IsEqualTo("project");
            await Assert.That(choices.SelectedValue).IsEqualTo("project");
            var noteShown = window.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t is { IsEffectivelyVisible: true, Text: { } text } && text.Contains("not offered by this server", StringComparison.Ordinal));
            await Assert.That(noteShown).IsEqualTo(!supported);
            await Assert.That(capture.VisibilityNote is null).IsEqualTo(supported);
            capture.AllowedRepos = "team/project";
            await capture.SaveAsync();
            Settle(window);
            await Assert.That(store.LoadProfile().DefaultVisibility).IsEqualTo("project");
            await Assert.That(store.LoadProfile().AllowedRepos).IsEquivalentTo(new[] { "team/project" });
            await Assert.That(capture.VisibilityNote).IsNull();
        } finally { window.Close(); }
    });

    [Test]
    public Task Scrolling_inside_a_rule_field_keeps_the_scrolled_page_title() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile {
                ServerUrl = "https://work.example",
                AllowedRepos = Enumerable.Range(0, 60).Select(i => $"team/repo{i}").ToArray(),
            }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications);
        var window = new SettingsWindow { DataContext = vm, Width = 760, Height = 520 };
        try {
            window.Show();
            Settle(window);
            var view = window.GetVisualDescendants().OfType<CaptureSettingsView>().Single();
            var page = view.GetVisualDescendants().OfType<ScrollViewer>().First();
            var input = view.FindControl<TextBox>("AllowedReposInput")!;
            var field = input.GetVisualDescendants().OfType<ScrollViewer>().Single();
            page.Offset = new Vector(0, 300);
            Settle(window);
            var title = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_CompactTitle");
            await Assert.That(title.Text).IsEqualTo("Privacy");
            var pageOffset = page.Offset;

            field.Offset = new Vector(0, 40);
            Settle(window);

            await Assert.That(field.Offset.Y).IsGreaterThan(0d);
            await Assert.That(page.Offset).IsEqualTo(pageOffset);
            await Assert.That(title.Text).IsEqualTo("Privacy");
            Click(window, window.FindControl<TabItem>("NotificationsTab")!);
            await Assert.That(title.Text).IsEqualTo("Notifications");
            Click(window, window.FindControl<TabItem>("PrivacyTab")!);
            await Assert.That(title.Text).IsEqualTo("Privacy");
        } finally { window.Close(); }
    });

    /// The sidebar groups pages by what they apply to: the profile card heads the current profile's
    /// pages, then the pages shared by every profile on this computer, then the desktop app's own.
    [Test]
    public Task Sidebar_groups_pages_by_profile_all_profiles_and_app() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Settle(window);
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;
            var order = tabs.Items.OfType<TabItem>()
                .Where(item => item.Name != "ProfilesTab")
                .Select(item => item is SettingsSectionHeader header ? $"[{header.Header}]" : AutomationProperties.GetName(item) ?? "")
                .ToList();

            await Assert.That(order).IsEquivalentTo([
                "Privacy", "Daemon", "Search", "Background intelligence",
                "[All profiles]", "Harnesses", "Accounts", "Usage data",
                "[App]", "Appearance", "Notifications", "Experimental app features", "About kcap"
            ], CollectionOrdering.Matching);
            await Assert.That(tabs.SelectedItem).IsSameReferenceAs(window.FindControl<TabItem>("PrivacyTab"));
        } finally { window.Close(); }
    });

    /// The sidebar's group labels read as headings with their own text, not as unnamed tabs a
    /// screen reader calls unavailable, and they offer nothing to select.
    [Test]
    public Task Sidebar_group_labels_are_named_headings_rather_than_tabs() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Settle(window);
            var peers = window.GetVisualDescendants().OfType<SettingsSectionHeader>()
                .Select(ControlAutomationPeer.CreatePeerForElement)
                .ToList();

            await Assert.That(peers.Select(peer => peer.GetName())).IsEquivalentTo(["All profiles", "App"]);
            foreach (var peer in peers) {
                await Assert.That(peer.GetAutomationControlType()).IsEqualTo(AutomationControlType.Text);
                await Assert.That(peer.GetHeadingLevel()).IsEqualTo(2);
                await Assert.That(peer.IsEnabled()).IsTrue();
                await Assert.That(peer.IsKeyboardFocusable()).IsFalse();
                await Assert.That(peer.GetProvider<ISelectionItemProvider>()).IsNull();
            }
            var profileHeading = ControlAutomationPeer.CreatePeerForElement(window.FindControl<TextBlock>("ProfileGroupHeading")!);
            await Assert.That(profileHeading.GetName()).IsEqualTo("Profile");
            await Assert.That(profileHeading.GetHeadingLevel()).IsEqualTo(2);
        } finally { window.Close(); }
    });

    [Test]
    public Task Reading_choices_work_from_the_keyboard() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, config => config with {
            Profiles = new() { ["work"] = new Profile { ServerUrl = "https://work.example" } },
        });
        var state = new AppStateStore(Config.PathTo("app-state.json"));
        using var reading = new DesktopAppearanceSettings(state, null, _ => { });
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, appearance: new AppearanceSettingsViewModel(UiScaleSetting.From(state, new AppState()), reading: reading));
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            window.FindControl<TabItem>("AppearanceTab")!.IsSelected = true;
            Settle(window);
            var lookAndFeel = window.FindControl<ListBox>("LookAndFeelPicker")!;
            var density = window.FindControl<ComboBox>("DensityPicker")!;
            var font = window.FindControl<ComboBox>("ReadingFontPicker")!;
            var contrast = window.FindControl<CheckBox>("HigherContrastToggle")!;
            var reduceMotion = window.FindControl<CheckBox>("ReduceMotionToggle")!;
            var classicItem = (ListBoxItem)lookAndFeel.ContainerFromIndex(0)!;
            await Assert.That(classicItem.IsSelected).IsTrue();
            await Assert.That(ControlAutomationPeer.CreatePeerForElement(classicItem).GetName()).IsEqualTo("Classic");
            await Assert.That(classicItem.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: "Beta", IsEffectivelyVisible: true })).IsFalse();
            await Assert.That(classicItem.Focus(NavigationMethod.Tab)).IsTrue();
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Settle(window);
            var modernItem = (ListBoxItem)lookAndFeel.ContainerFromIndex(1)!;
            await Assert.That(modernItem is { IsFocused: true, IsSelected: true }).IsTrue();
            await Assert.That(ControlAutomationPeer.CreatePeerForElement(modernItem).GetName()).IsEqualTo("Modern (Beta)");
            await Assert.That(modernItem.GetVisualDescendants().OfType<TextBlock>().Any(t => t is { Text: "Beta", IsEffectivelyVisible: true })).IsTrue();
            foreach (var picker in new[] { density, font }) {
                await Assert.That(picker.Focus(NavigationMethod.Tab)).IsTrue();
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                Settle(window);
            }
            foreach (var toggle in new[] { contrast, reduceMotion }) {
                await Assert.That(toggle.Focus(NavigationMethod.Tab)).IsTrue();
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Settle(window);
            }
            await reading.PendingSave;
            await Assert.That(reading.LookAndFeel).IsEqualTo(DesktopLookAndFeel.Modern);
            await Assert.That(reading.Density).IsEqualTo(DesktopDensity.Compact);
            await Assert.That(reading.ReadingFont).IsEqualTo(DesktopReadingFont.Monospace);
            await Assert.That(reading.HighContrast).IsTrue();
            await Assert.That(reading.ReduceMotion).IsTrue();
            await Assert.That(density.SelectedItem).IsEqualTo(DesktopDensity.Compact);
        } finally { window.Close(); }
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task Appearance_offers_three_keyboard_choices(bool lightAvailable) => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, config => config with {
            Profiles = new() { ["work"] = new Profile { ServerUrl = "https://work.example" } },
        });
        var state = new AppStateStore(Config.PathTo("app-state.json"));
        var palette = new DesktopPalette(Application.Current!);
        using var scheme = new DesktopColorSchemeSettings(state, null,
            theme => (theme != DesktopTheme.Light || lightAvailable) && palette.TryApply(theme), () => true, System.Reactive.Linq.Observable.Never<System.Reactive.Unit>());
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, appearance: new AppearanceSettingsViewModel(UiScaleSetting.From(state, new AppState()), scheme));
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            window.FindControl<TabItem>("AppearanceTab")!.IsSelected = true;
            Settle(window);
            var picker = window.FindControl<ListBox>("ColorSchemePicker")!;
            var auto = (ListBoxItem)picker.ContainerFromIndex(0)!;
            await Assert.That(auto.IsSelected).IsTrue();
            await Assert.That(auto.Focus(NavigationMethod.Tab)).IsTrue();
            if (lightAvailable) {
                window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                Settle(window);
                await Assert.That(scheme.Selected).IsEqualTo(DesktopColorScheme.Light);
            }
            var next = lightAvailable ? PhysicalKey.ArrowRight : PhysicalKey.End;
            window.KeyPressQwerty(next, RawInputModifiers.None);
            window.KeyReleaseQwerty(next, RawInputModifiers.None);
            Settle(window);
            var dark = (ListBoxItem)picker.ContainerFromIndex(2)!;
            await Assert.That(dark is { IsFocused: true, IsSelected: true }).IsTrue();
            await Assert.That(scheme.Selected).IsEqualTo(DesktopColorScheme.Dark);
            await Assert.That(ControlAutomationPeer.CreatePeerForElement(dark).GetName()).IsEqualTo("Dark");
            Click(window, picker.ContainerFromIndex(1)!);
            var expected = lightAvailable ? DesktopColorScheme.Light : DesktopColorScheme.Dark;
            await Assert.That(scheme.Selected).IsEqualTo(expected);
            await Assert.That(picker.SelectedItem).IsEqualTo(expected);
            if (lightAvailable) await scheme.SelectAsync(expected);
            await Assert.That((await state.LoadAsync()).DesktopColorScheme).IsEqualTo(lightAvailable ? "light" : "dark");
        } finally {
            window.Close();
            palette.TryApply(DesktopTheme.Light);
        }
    });

    /// <summary>The usage-data switch reaches a screen reader as a checkbox with its state, not as a plain button, and
    /// toggling it through its automation peer changes the setting.</summary>
    [Test]
    public Task The_usage_data_switch_is_a_checkbox_to_assistive_technology() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        var probe = TelemetryProbe.Start(TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl), Config.Root);
        TelemetryTestGuards.AssertEnabled("app", Config.Root, probe.Telemetry);
        var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, privacy: privacy);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("UsageDataTab")!);
            var peer = ControlAutomationPeer.CreatePeerForElement(window.FindControl<ToggleSwitch>("UsageDataSwitch")!);

            await Assert.That(peer.GetAutomationControlType()).IsEqualTo(AutomationControlType.CheckBox);
            await Assert.That(peer.GetName()).IsEqualTo("Share usage data");
            var toggle = peer.GetProvider<IToggleProvider>()!;
            await Assert.That(toggle.ToggleState).IsEqualTo(ToggleState.On);

            toggle.Toggle();
            Settle(window);

            await Assert.That(privacy.SendUsageData).IsFalse();
            await Assert.That(toggle.ToggleState).IsEqualTo(ToggleState.Off);
        } finally { window.Close(); }
    });

    /// <summary>Local server downloads cannot be turned off, so its switch reaches a screen reader as on and unavailable,
    /// and stays on whatever the usage-data switch says.</summary>
    [Test]
    public Task The_local_server_downloads_switch_is_on_and_locked() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        var probe = TelemetryProbe.Start(TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl), Config.Root);
        var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));
        using var notifications = new NotificationSettingsService(Config.PathTo("notifications.json"));
        using var vm = MakeViewModel(notifications, privacy: privacy);
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            Click(window, window.FindControl<TabItem>("UsageDataTab")!);
            privacy.SendUsageData = false;
            Settle(window);
            var peer = ControlAutomationPeer.CreatePeerForElement(window.FindControl<ToggleSwitch>("LocalBundleSwitch")!);

            await Assert.That(peer.GetName()).IsEqualTo("Local server downloads");
            await Assert.That(peer.IsEnabled()).IsFalse();
            await Assert.That(peer.GetProvider<IToggleProvider>()!.ToggleState).IsEqualTo(ToggleState.On);
        } finally { window.Close(); }
    });

    SettingsViewModel MakeViewModel(NotificationSettingsService notifications, IDesktopNotificationAccess? access = null,
            HarnessesSettingsViewModel? harnesses = null, CaptureSettingsViewModel? capture = null, AboutSettingsViewModel? about = null,
            AppearanceSettingsViewModel? appearance = null, PrivacySettingsViewModel? privacy = null) {
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap());
        return new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "https://work.example"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask,
            (_, _) => Task.FromResult(true), notificationSettings: notifications, notificationAccess: access, harnesses: harnesses, capture: capture) { About = about, Appearance = appearance, Privacy = privacy };
    }

    static async Task WaitUntilAsync(Func<bool> ready) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    /// <summary>With a local server, Settings carries its search choice, and opening it for search lands on that
    /// tab. Every line of the choice fits inside the tab: the longest option label wraps rather than clipping.</summary>
    [Test]
    public Task The_search_tab_holds_the_local_search_choice_within_its_width() => AvaloniaSession.RunOnUiAsync(async () => {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "http://localhost:5000", Daemon = new DaemonSettings { Name = "daemon-a", MaxAgents = 5 } }
        } });
        var cli = new FakeKcapCli();
        LocalUpgradeController? upgrade = null;
        var search = new LocalSearchController(() => cli, action => action(), held: () => upgrade?.Running == true);
        upgrade = new LocalUpgradeController(() => cli, action => action(), held: () => search.Running);
        LocalEmbeddingModelManifest offered = new("builtin-test", 1, new('e', 64), [new("model.onnx", new('f', 64), 300L * 1024 * 1024)]);
        using var local = new LocalSearchViewModel(() => LocalEmbeddingSetting.Ollama("mxbai-embed-large"),
            _ => Task.FromResult<LocalEmbeddingModelManifest?>(offered),
            new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected)), search, upgrade, () => Task.CompletedTask,
            CancellationToken.None, ImmediateScheduler.Instance);
        var service = new FakeDaemonClientService();
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, ["settings/1"]));
        service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(active: 0));
        using var vm = new SettingsViewModel(new SettingsProfileStore(Config.Root, "work", "http://localhost:5000"),
            service, new ScriptedLocalControlOps(), (_, _) => Task.FromResult(false),
            (_, _) => Task.FromResult<MutationOutcome>(new MutationOutcome.Succeeded()),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(false), true, Task.CompletedTask, (_, _) => Task.FromResult(true)) {
            Search = local,
        };
        var window = new SettingsWindow { DataContext = vm };
        try {
            window.Show();
            window.ShowSearch();
            Settle(window);
            var tabs = window.FindControl<TabControl>("SettingsTabs")!;

            await Assert.That(window.FindControl<TabItem>("SearchTab")!.IsVisible).IsTrue();
            await Assert.That(tabs.SelectedItem).IsSameReferenceAs(window.FindControl<TabItem>("SearchTab"));
            var choice = tabs.GetVisualDescendants().OfType<SearchChoiceView>().Single();
            await Assert.That(choice.IsEffectivelyVisible).IsTrue();
            await Assert.That(tabs.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SearchApplyButton").IsEffectivelyVisible).IsTrue();
            await Assert.That(tabs.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SearchCurrentText").Text)
                .IsEqualTo("Searches by meaning with mxbai-embed-large.");

            var clipped = choice.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
                // A line wider than its box is cut off at the box, so the text's own layout is what overflows.
                .Where(t => t.TextLayout.Width > t.Bounds.Width + 0.5
                         || t.TranslatePoint(new Point(t.Bounds.Width, 0), choice) is not { } right || right.X > choice.Bounds.Width + 0.5)
                .Select(t => t.Text).ToList();
            await Assert.That(clipped).IsEmpty();
        } finally { window.Close(); }
    });

    static void Settle(Window window) {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    static void Click(Window window, Control target) {
        Settle(window);
        var centre = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("Click target is not under the window.");
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Settle(window);
    }

    static void Drag(Window window, Control target, double startX, double deltaX) {
        Settle(window);
        var start = target.TranslatePoint(new Point(startX, target.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("Drag target is not under the window.");
        var end = new Point(start.X + deltaX, start.Y);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end);
        window.MouseUp(end, MouseButton.Left);
        Settle(window);
    }
}
