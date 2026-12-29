using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.App.Tests.Unit.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Setup;
using NSubstitute;

namespace Capacitor.App.Tests.Unit.ViewModels;

[NotInParallel("AvaloniaSession")]
public class HarnessesSettingsViewModelTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    SettingsProfileStore Seed() {
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new() {
            ["work"] = new Profile { ServerUrl = "https://work.example" }
        } });
        return new SettingsProfileStore(Config.Root, "work", "https://work.example");
    }

    [Test]
    public Task Rescan_detects_new_harnesses_and_connect_handles_failure_then_retry() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        var wired = false;
        var detected = new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, false) };
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(detected), isWired: _ => wired);
        await vm.RescanAsync();
        await Assert.That(vm.Rows.Count).IsEqualTo(1);
        var row = vm.Rows[0];
        await Assert.That(row.Signal).IsEqualTo("Installed on this computer");
        await Assert.That(row.ConnectionLabel).IsNull();
        await Assert.That(row.ConsentNote).IsNotNull();
        cli.PluginInstallAsync("--codex", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new ProcessResult(1, "", "installation failed", false), new ProcessResult(0, "", "", false));
        await vm.ConnectAsync(row);
        await Assert.That(row.Message!).DoesNotContain("installation failed");
        await Assert.That(row.Details).IsEqualTo("installation failed");
        wired = true;
        await vm.ConnectAsync(row);
        await Assert.That(row.Message!).Contains("Setup completed");
        await Assert.That(row.ConnectionLabel).IsEqualTo("Recording");
        detected[HarnessId.Cursor] = new(false, true);
        await vm.RescanAsync();
        await Assert.That(vm.Rows.Count).IsEqualTo(2);
        await Assert.That(vm.Rows.Single(r => r.Id == HarnessId.Cursor).Signal).Contains("settings folder");
    });

    /// <summary>Grok Bot is no coding tool: its switch shows only where the app is found, reads the attached
    /// profile's own setting, and writes nothing but that setting.</summary>
    [Test]
    public Task The_grok_bot_switch_shows_where_the_app_is_found_and_writes_the_profiles_setting() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var found = false;
        var cli   = Substitute.For<IKcapCli>();
        using var vm = new HarnessesSettingsViewModel(store, cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent>()),
            grokBotFound: () => found);

        await vm.RescanAsync();
        await Assert.That(vm.GrokBotShown).IsFalse();
        await vm.ToggleGrokBotAsync();
        await Assert.That(store.LoadProfile().GrokBot).IsNull();

        found = true;
        await vm.RescanAsync();
        await Assert.That(vm.GrokBotShown).IsTrue();
        await Assert.That(vm.GrokBotRecording).IsFalse();

        await vm.ToggleGrokBotAsync();
        await Assert.That(vm.GrokBotRecording).IsTrue();
        await Assert.That(vm.GrokBotMessage).IsEqualTo(HarnessesSettingsViewModel.GrokBotOn);
        await Assert.That(store.LoadProfile().GrokBot!.Record!.Value).IsTrue();

        await vm.RescanAsync();
        await Assert.That(vm.GrokBotRecording).IsTrue();

        await vm.ToggleGrokBotAsync();
        await Assert.That(vm.GrokBotMessage).IsEqualTo(HarnessesSettingsViewModel.GrokBotOff);
        await Assert.That(store.LoadProfile().GrokBot!.Record!.Value).IsFalse();
        await Assert.That(cli.ReceivedCalls()).IsEmpty();
    });

    /// <summary>A gateway records with no Grok Bot app on the computer, so a profile that is recording keeps
    /// its switch there: hidden, it would leave nowhere to turn recording off.</summary>
    [Test]
    public Task A_recording_profile_keeps_the_grok_bot_switch_where_no_app_is_found() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var found = true;
        using var vm = new HarnessesSettingsViewModel(store, Substitute.For<IKcapCli>(),
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent>()),
            grokBotFound: () => found);

        await vm.RescanAsync();
        await vm.ToggleGrokBotAsync();
        found = false;
        await vm.RescanAsync();

        await Assert.That(vm.GrokBotShown).IsTrue();
        await Assert.That(vm.GrokBotRecording).IsTrue();

        var config = AppConfig.GetConfigPath(Config.Root);
        var saved  = await File.ReadAllTextAsync(config);
        await File.WriteAllTextAsync(config, "{not json");
        await vm.RescanAsync();

        await Assert.That(vm.GrokBotShown).IsTrue();
        await Assert.That(vm.GrokBotMessage).IsEqualTo(HarnessesSettingsViewModel.GrokBotUnread);

        await File.WriteAllTextAsync(config, saved);
        await vm.RescanAsync();
        await vm.ToggleGrokBotAsync();
        await Assert.That(store.LoadProfile().GrokBot!.Record!.Value).IsFalse();

        await vm.RescanAsync();
        await Assert.That(vm.GrokBotShown).IsFalse();
    });

    /// <summary>The daemon keeps its last answer when the config cannot be read, so the switch keeps what it
    /// showed and says it is unsure: off would read as an opt-out the daemon never saw.</summary>
    [Test]
    public Task An_unreadable_setting_keeps_the_grok_bot_switch_as_it_was_and_says_so() => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        using var vm = new HarnessesSettingsViewModel(store, Substitute.For<IKcapCli>(),
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent>()),
            grokBotFound: () => true);

        await vm.RescanAsync();
        await vm.ToggleGrokBotAsync();
        await File.WriteAllTextAsync(AppConfig.GetConfigPath(Config.Root), "{not json");
        await vm.RescanAsync();

        await Assert.That(vm.GrokBotShown).IsTrue();
        await Assert.That(vm.GrokBotRecording).IsTrue();
        await Assert.That(vm.GrokBotMessage).IsEqualTo(HarnessesSettingsViewModel.GrokBotUnread);
    });

    /// <summary>Codex hooks in place that Codex has not trusted record nothing, so the row asks for the approval
    /// instead of reading Recording, and reads Recording once a rescan finds them trusted.</summary>
    [Test]
    public Task Untrusted_codex_hooks_need_approval_rather_than_read_recording() => AvaloniaSession.RunOnUiAsync(async () => {
        var untrusted = true;
        using var vm = new HarnessesSettingsViewModel(Seed(), Substitute.For<IKcapCli>(),
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
                new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, true) }),
            isWired: _ => true, isUntrusted: (_, _) => untrusted);
        await vm.RescanAsync();
        var row = vm.Rows[0];

        await Assert.That(row.IsConfigured).IsTrue();
        await Assert.That(row.ConnectionLabel).IsEqualTo("Needs approval in Codex");
        await Assert.That(row.ConnectionTip!).Contains("codex exec never asks");
        await Assert.That(row.NeedsAttention).IsTrue();
        await Assert.That(row.ShowRecordingStatus).IsFalse();

        untrusted = false;
        await vm.RescanAsync();

        await Assert.That(vm.Rows[0].ConnectionLabel).IsEqualTo("Recording");
        await Assert.That(vm.Rows[0].NeedsAttention).IsFalse();
    });

    /// <summary>Connecting rewrites the hooks, so the answer stored for the old files says nothing about the new ones:
    /// a connect asks the tool, while a rescan reads only the stored answer.</summary>
    [Test]
    public Task A_connect_asks_the_tool_whether_it_trusts_the_hooks_it_just_got() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        cli.PluginInstallAsync("--codex", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new ProcessResult(0, "", "", false));
        var asked = new List<bool>();
        using var vm = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
                new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, false) }),
            isWired: _ => true, isUntrusted: (_, askTool) => { asked.Add(askTool); return askTool; });
        await vm.RescanAsync();

        await Assert.That(vm.Rows[0].ConnectionLabel).IsEqualTo("Recording");

        await vm.ConnectAsync(vm.Rows[0]);

        await Assert.That(vm.Rows[0].ConnectionLabel).IsEqualTo("Needs approval in Codex");
        await Assert.That(string.Join(",", asked)).IsEqualTo("False,True");
    });

    [Test]
    public Task Setup_and_rescan_do_not_overlap_and_timeout_is_not_success() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        var completion = new TaskCompletionSource<ProcessResult>();
        cli.PluginInstallAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(completion.Task);
        var scans = 0;
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => {
            scans++;
            return Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> {
                [HarnessId.Claude] = new(true, true)
            });
        });
        await vm.RescanAsync();
        var operation = vm.ConnectAsync(vm.Rows[0]);
        await Assert.That(vm.Busy).IsTrue();
        await vm.RescanAsync();
        await vm.ConnectAsync(vm.Rows[0]);
        await Assert.That(scans).IsEqualTo(1);
        completion.SetResult(new ProcessResult(0, "", "", true));
        await operation;
        await Assert.That(vm.Rows[0].Message!).Contains("timed out");
        await Assert.That(vm.Busy).IsFalse();
        await cli.Received(1).PluginInstallAsync(HarnessId.Claude.PluginInstallFlag, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>());
    });

    [Test]
    public Task Repointed_profile_refuses_setup_before_spawning_cli() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
            new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, true) }));
        await vm.RescanAsync();
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new(c.Profiles) {
            ["work"] = c.Profiles["work"] with { ServerUrl = "https://replacement.example" }
        } });
        await vm.ConnectAsync(vm.Rows[0]);
        await Assert.That(vm.Rows[0].Message!).Contains("profile changed");
        await cli.DidNotReceive().PluginInstallAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>());
    });
    [Test]
    public Task Unselecting_a_connected_harness_removes_setup_and_refreshes_its_state() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        var wired = true;
        cli.PluginRemoveAsync("--codex", Arg.Any<CancellationToken>()).Returns(_ => {
            wired = false;
            return new ProcessResult(0, "", "", false);
        });
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
            new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, true) }), isWired: _ => wired);
        await vm.RescanAsync();
        var row = vm.Rows[0];
        await vm.ToggleConnectionAsync(row);
        await Assert.That(row.IsConfigured).IsFalse();
        await Assert.That(row.Message!).Contains("Disconnected");
        await vm.ToggleConnectionAsync(row);
        await cli.Received(1).PluginInstallAsync("--codex", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>());
    });

    [Test]
    [Arguments(1, false, "removal failed")]
    [Arguments(0, true, "")]
    [Arguments(0, false, "")]
    public Task Removal_never_reports_success_while_still_wired_or_when_the_cli_fails(int exit, bool timedOut, string stderr) => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        cli.PluginRemoveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new ProcessResult(exit, "", stderr, timedOut));
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
            new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Claude] = new(true, true) }), isWired: _ => true);
        await vm.RescanAsync();
        var row = vm.Rows[0];
        await vm.ToggleConnectionAsync(row);
        await Assert.That(row.IsConfigured).IsTrue();
        await Assert.That(row.Message!).DoesNotContain("Disconnected");
        await Assert.That(row.Message).IsNotNullOrEmpty();
    });

    [Test]
    public Task Disconnect_holds_the_busy_gate_and_refuses_a_repointed_profile() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        var completion = new TaskCompletionSource<ProcessResult>();
        cli.PluginRemoveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(completion.Task);
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
            new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, true) }), isWired: _ => true);
        await vm.RescanAsync();
        var row = vm.Rows[0];
        var removal = vm.ToggleConnectionAsync(row);
        await Assert.That(vm.Busy).IsTrue();
        await vm.ToggleConnectionAsync(row);
        await vm.ConnectAsync(row);
        await vm.RescanAsync();
        completion.SetResult(new ProcessResult(0, "", "", false));
        await removal;
        await cli.Received(1).PluginRemoveAsync("--codex", Arg.Any<CancellationToken>());
        ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new(c.Profiles) {
            ["work"] = c.Profiles["work"] with { ServerUrl = "https://replacement.example" }
        } });
        await vm.ToggleConnectionAsync(row);
        await Assert.That(row.Message!).Contains("profile changed");
        await cli.Received(1).PluginRemoveAsync("--codex", Arg.Any<CancellationToken>());
    });

    [Test]
    public Task Disconnect_keeps_cleanup_warnings_visible_when_user_owned_tools_are_preserved() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        var wired = true;
        cli.PluginRemoveAsync("--codex", Arg.Any<CancellationToken>()).Returns(_ => {
            wired = false;
            return new ProcessResult(0, "", "Some MCP entries were preserved because they were edited. Review config.toml.", false);
        });
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
            new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Codex] = new(true, true) }), isWired: _ => wired);
        await vm.RescanAsync();
        var row = vm.Rows[0];
        await vm.ToggleConnectionAsync(row);
        await Assert.That(row.IsConfigured).IsFalse();
        await Assert.That(row.ErrorTitle).IsEqualTo("Finished with warnings");
        await Assert.That(row.IsWarning).IsTrue();
        await Assert.That(row.Message).IsEqualTo(HarnessesSettingsViewModel.PartlyRemoved);
        await Assert.That(row.Details!).Contains("preserved");
    });


    /// Looking for tools is read-only, so it holds nothing Settings would wait on to close.
    [Test]
    public Task Rescanning_is_scanning_not_busy() => AvaloniaSession.RunOnUiAsync(async () => {
        var detect = new TaskCompletionSource<IReadOnlyDictionary<HarnessId, DetectedAgent>>();
        using var vm = new HarnessesSettingsViewModel(Seed(), Substitute.For<IKcapCli>(), _ => detect.Task);
        var scan = vm.RescanAsync();
        await Assert.That(vm.Scanning).IsTrue();
        await Assert.That(vm.Busy).IsFalse();
        detect.SetResult(new Dictionary<HarnessId, DetectedAgent>());
        await scan;
        await Assert.That(vm.Scanning).IsFalse();
    });

    /// Hooks call the bare kcap command, so a connect whose terminal command could not be put on
    /// the PATH installs nothing and says why.
    [Test]
    public Task Connect_stops_when_the_terminal_command_cannot_be_installed() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        using var vm = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Claude] = new(true, true) }),
            ensureTerminalCommand: _ => Task.FromResult<string?>("Cancelled. Nothing changed."));
        await vm.RescanAsync();
        await vm.ConnectAsync(vm.Rows[0]);
        await Assert.That(vm.Rows[0].ErrorTitle).IsNotNull();
        await Assert.That(vm.Rows[0].Message).IsEqualTo("Cancelled. Nothing changed.");
        await cli.DidNotReceive().PluginInstallAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>());
    });

    /// Install only ever adds, so turning the tools off for a recorded tool takes everything out
    /// and puts the hooks back alone; nothing on disk says tools are there, so the answer is kept.
    [Test]
    public Task Turning_tools_off_reinstalls_the_hooks_alone_and_remembers_it() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        cli.PluginRemoveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new ProcessResult(0, "", "", false));
        cli.PluginInstallAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new ProcessResult(0, "", "", false));
        var memory = new AppStateStore(Config.Root.Path("app-state.json"));
        using var vm = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Cursor] = new(false, true) }),
            isWired: _ => true, toolsMemory: memory);
        await vm.RescanAsync();
        var row = vm.Rows[0];
        await Assert.That(row.Tools).IsTrue();

        await vm.ToggleToolsAsync(row);

        Received.InOrder(() => {
            cli.PluginRemoveAsync(HarnessId.Cursor.PluginInstallFlag, Arg.Any<CancellationToken>());
            cli.PluginInstallAsync(HarnessId.Cursor.PluginInstallFlag, Arg.Any<CancellationToken>(),
                Arg.Is<IReadOnlyList<string>?>(o => o != null && o.SequenceEqual(new[] { "--skip-cursor-mcp", "--skip-cursor-skills" })));
        });
        await Assert.That(row.Tools).IsFalse();
        await Assert.That((await memory.LoadAsync()).HarnessToolsByVendor!["cursor"]).IsFalse();

        using var reopened = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Cursor] = new(false, true) }),
            isWired: _ => true, toolsMemory: memory);
        await reopened.RescanAsync();
        await Assert.That(reopened.Rows[0].Tools).IsFalse();
    });

    /// <summary>The combined row reports recording once both members record.</summary>
    [Test]
    public Task One_row_for_cursor_and_grok_switches_both() => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId> { HarnessId.Grok };
        var cli = new FakeKcapCli {
            PluginInstallBehavior = (flag, _) => {
                wired.Add(flag == "--grok" ? HarnessId.Grok : HarnessId.Cursor);
                return Task.FromResult(new ProcessResult(0, "", "", false));
            },
        };
        using var vm = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> {
                [HarnessId.Cursor] = new(true, true), [HarnessId.Grok] = new(true, true),
            }),
            isWired: id => wired.Contains(id));
        await vm.RescanAsync();

        var row = vm.Rows.Single(r => r.Label == "Cursor/Grok Build");
        await Assert.That(vm.Rows.Count).IsEqualTo(1);
        await Assert.That(row.IsConfigured).IsFalse();

        await vm.ToggleConnectionAsync(row);

        await Assert.That(cli.PluginRecordingCalls).IsEquivalentTo([("--grok", true), ("--cursor", true)]);
        await Assert.That(cli.PluginInstallCalls).IsEmpty();
        await Assert.That(row.IsConfigured).IsTrue();
        await Assert.That(row.ConnectionLabel).IsEqualTo("Recording");
    });

    static HarnessesSettingsViewModel CursorAndGrok(SettingsProfileStore store, FakeKcapCli cli, HashSet<HarnessId> wired,
            Func<bool>? grokMcpEnabled = null, IAppStateStore? toolsMemory = null) =>
        new(store, cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> {
                [HarnessId.Cursor] = new(true, true), [HarnessId.Grok] = new(true, true),
            }),
            isWired: id => wired.Contains(id), toolsMemory: toolsMemory, grokMcpEnabled: grokMcpEnabled);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task Combined_row_checks_Grok_mcp_independently_of_recording(bool grokMcpEnabled) => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId> { HarnessId.Cursor, HarnessId.Grok };
        using var vm = CursorAndGrok(Seed(), Tracking(wired), wired, () => grokMcpEnabled);
        await vm.RescanAsync();

        await Assert.That(vm.Rows.Single().Tools).IsEqualTo(grokMcpEnabled);
    });

    [Test]
    public Task Turning_recording_off_preserves_each_members_existing_tools() => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId> { HarnessId.Cursor, HarnessId.Grok };
        var cli = Tracking(wired);
        var memory = new AppStateStore(Config.PathTo("app-state.json"));
        using var vm = CursorAndGrok(Seed(), cli, wired, () => false, memory);
        await vm.RescanAsync();
        var row = vm.Rows.Single();

        await vm.ToggleConnectionAsync(row);

        await Assert.That(cli.PluginRecordingCalls).IsEquivalentTo([("--grok", false), ("--cursor", false)]);
        await Assert.That(cli.PluginRemoveCalls).IsEmpty();
        await Assert.That(cli.PluginInstallCalls).IsEmpty();
        await Assert.That(row.ErrorTitle).IsNull();
        await vm.RescanAsync();
        row = vm.Rows.Single();
        await Assert.That(row.ToolsOf(HarnessId.Cursor)).IsTrue();
        await Assert.That(row.ToolsOf(HarnessId.Grok)).IsFalse();
    });

    [Test]
    public Task Repairing_Grok_recording_leaves_partially_enabled_tools_alone() => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId>();
        var cli = Tracking(wired);
        using var vm = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
                new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Grok] = new(true, true) }),
            isWired: wired.Contains, grokMcpEnabled: () => false);
        await vm.RescanAsync();

        await vm.ConnectAsync(vm.Rows.Single());

        await Assert.That(cli.PluginRecordingCalls).IsEquivalentTo([("--grok", true)]);
        await Assert.That(cli.PluginInstallCalls).IsEmpty();
        await Assert.That(vm.Rows.Single().IsConfigured).IsTrue();
    });

    static FakeKcapCli Tracking(HashSet<HarnessId> wired, HarnessId? keptOnRemove = null) => new() {
        PluginInstallBehavior = (flag, _) => {
            wired.Add(flag == "--grok" ? HarnessId.Grok : HarnessId.Cursor);
            return Task.FromResult(new ProcessResult(0, "", "", false));
        },
        PluginRemoveBehavior = (flag, _) => {
            var id = flag == "--grok" ? HarnessId.Grok : HarnessId.Cursor;
            if (id != keptOnRemove) wired.Remove(id);
            return Task.FromResult(new ProcessResult(0, "", "", false));
        },
    };

    /// <summary>Cursor records and Grok does not: the row says so, rather than reading as tools only.</summary>
    [Test]
    public Task A_merged_row_with_one_member_recording_names_it() => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId> { HarnessId.Cursor };
        using var vm = CursorAndGrok(Seed(), Tracking(wired), wired);
        await vm.RescanAsync();
        var row = vm.Rows.Single();

        await Assert.That(row.IsConfigured).IsFalse();
        await Assert.That(row.ToolsOnly).IsFalse();
        await Assert.That(row.ConnectionLabel).IsEqualTo("Recording Cursor only");
        await Assert.That(row.ConnectionTip!).Contains("not Grok Build's");
    });

    /// <summary>Changing tools preserves each member's recording state.</summary>
    [Test]
    public Task A_tools_change_on_the_merged_row_keeps_each_members_recording() => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId> { HarnessId.Cursor };
        var cli = Tracking(wired);
        cli.PluginInstallBehavior = (flag, _) => {
            if (!cli.PluginInstallOptions[^1].Contains("--tools-only"))
                wired.Add(flag == "--grok" ? HarnessId.Grok : HarnessId.Cursor);
            return Task.FromResult(new ProcessResult(0, "", "", false));
        };
        using var vm = CursorAndGrok(Seed(), cli, wired);
        await vm.RescanAsync();
        var row = vm.Rows.Single();

        await vm.ToggleToolsAsync(row);

        await Assert.That(wired).IsEquivalentTo([HarnessId.Cursor]);
        await Assert.That(cli.PluginInstallCalls).IsEquivalentTo(new string?[] { "--grok", "--cursor" });
        var grok = cli.PluginInstallCalls.IndexOf("--grok");
        var cursor = cli.PluginInstallCalls.IndexOf("--cursor");
        await Assert.That(cli.PluginInstallOptions[grok]).Contains("--tools-only");
        await Assert.That(cli.PluginInstallOptions[cursor]).DoesNotContain("--tools-only");
        await Assert.That(row.ErrorTitle).IsNull();
        await Assert.That(row.Message!).DoesNotContain("Disconnected");
    });

    /// <summary>One member still recording after a disconnect is a failed disconnect, not a finished one.</summary>
    [Test]
    public Task A_disconnect_that_leaves_one_member_recording_is_reported() => AvaloniaSession.RunOnUiAsync(async () => {
        var wired = new HashSet<HarnessId> { HarnessId.Cursor, HarnessId.Grok };
        using var vm = CursorAndGrok(Seed(), Tracking(wired, keptOnRemove: HarnessId.Grok), wired);
        await vm.RescanAsync();
        var row = vm.Rows.Single();
        await vm.ToggleToolsAsync(row);

        await vm.ToggleConnectionAsync(row);

        await Assert.That(wired).IsEquivalentTo([HarnessId.Grok]);
        await Assert.That(row.ErrorTitle).IsNotNull();
    });

    [Test]
    [Arguments(1, false)]
    [Arguments(0, true)]
    [Arguments(-1, false)]
    public Task Failed_reinstall_does_not_confirm_remembered_tools_after_rescan_or_reopen(int exitCode, bool timedOut) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        var cli = Substitute.For<IKcapCli>();
        var wired = true;
        var retry = false;
        cli.PluginRemoveAsync("--cursor", Arg.Any<CancellationToken>()).Returns(_ => {
            wired = false;
            return new ProcessResult(0, "", "", false);
        });
        cli.PluginInstallAsync("--cursor", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(_ => {
            if (!retry && exitCode == -1) throw new InvalidOperationException("reinstall could not start");
            if (!retry) return new ProcessResult(exitCode, "", "reinstall failed", timedOut);
            wired = true;
            return new ProcessResult(0, "", "", false);
        });
        var memory = new AppStateStore(Config.PathTo("app-state.json"));
        await memory.UpdateAsync(state => state with { HarnessToolsByVendor = new Dictionary<string, bool> { ["cursor"] = true } });
        static Task<IReadOnlyDictionary<HarnessId, DetectedAgent>> Detect(CancellationToken _) =>
            Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Cursor] = new(false, true) });
        using var vm = new HarnessesSettingsViewModel(store, cli, Detect, isWired: _ => wired, toolsMemory: memory);
        await vm.RescanAsync();
        var row = vm.Rows.Single();

        await vm.ToggleToolsAsync(row);

        await Assert.That(row.IsConfigured).IsFalse();
        await Assert.That(row.ErrorTitle).IsNotNull();
        await Assert.That(row.ToolsOnly).IsFalse();
        await Assert.That(row.ConnectionLabel).IsEqualTo("Setup unverified");
        await Assert.That((await memory.LoadAsync()).HarnessToolsByVendor!["cursor"]).IsTrue();
        await vm.RescanAsync();
        await Assert.That(vm.Rows.Single().ConnectionLabel).IsEqualTo("Setup unverified");
        using var reopened = new HarnessesSettingsViewModel(store, cli, Detect, isWired: _ => wired, toolsMemory: memory);
        await reopened.RescanAsync();
        await Assert.That(reopened.Rows.Single().ToolsOnly).IsFalse();
        await Assert.That(reopened.Rows.Single().ConnectionLabel).IsEqualTo("Setup unverified");

        retry = true;
        await reopened.ConnectAsync(reopened.Rows.Single());
        await reopened.RescanAsync();
        await Assert.That(reopened.Rows.Single().ConnectionLabel).IsEqualTo("Recording");
        await Assert.That(reopened.Rows.Single().ErrorTitle).IsNull();
    });

    [Test]
    public Task Tools_for_an_unrecorded_tool_install_tools_only() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        cli.PluginInstallAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new ProcessResult(0, "", "", false));
        using var vm = new HarnessesSettingsViewModel(Seed(), cli,
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Gemini] = new(true, true) }),
            isWired: _ => false);
        await vm.RescanAsync();
        await vm.ToggleToolsAsync(vm.Rows[0]);
        await cli.DidNotReceive().PluginRemoveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await cli.Received(1).PluginInstallAsync(HarnessId.Gemini.PluginInstallFlag, Arg.Any<CancellationToken>(),
            Arg.Is<IReadOnlyList<string>?>(o => o != null && o.SequenceEqual(new[] { "--tools-only" })));
        await Assert.That(vm.Rows[0].ToolsOnly).IsTrue();
    });

    [Test]
    public Task A_removal_warning_survives_the_reinstall_that_follows_it() => AvaloniaSession.RunOnUiAsync(async () => {
        var cli = Substitute.For<IKcapCli>();
        cli.PluginRemoveAsync("--cursor", Arg.Any<CancellationToken>())
            .Returns(new ProcessResult(0, "", "Some MCP entries were preserved because they were edited.", false));
        cli.PluginInstallAsync("--cursor", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new ProcessResult(0, "", "", false));
        using var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
            new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Cursor] = new(true, true) }), isWired: _ => true);
        await vm.RescanAsync();
        var row = vm.Rows[0];
        await vm.ToggleToolsAsync(row);

        await Assert.That(row.Tools).IsFalse();
        await Assert.That(row.ErrorTitle).IsEqualTo("Finished with warnings");
        await Assert.That(row.Message).IsEqualTo(HarnessesSettingsViewModel.PartlyKept);
        await Assert.That(row.Details!).Contains("preserved");
    });

    /// <summary>A managed Grok Bot setting shows as managed and a click writes nothing, also when management
    /// arrived after the page last looked.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task A_managed_grok_bot_switch_writes_nothing(bool managedAfterScan) => AvaloniaSession.RunOnUiAsync(async () => {
        var store = Seed();
        const string managed = """{"profiles":{"work":{"grok_bot":{"record":true}}}}""";
        if (!managedAfterScan) Config.Manage(managed);
        using var vm = new HarnessesSettingsViewModel(store, Substitute.For<IKcapCli>(),
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent>()),
            grokBotFound: () => true);

        await vm.RescanAsync();
        if (managedAfterScan) {
            await Assert.That(vm.GrokBotManaged).IsFalse();
            Config.Manage(managed);
            await vm.ToggleGrokBotAsync();
        }
        await Assert.That(vm.GrokBotManaged).IsTrue();
        await Assert.That(vm.GrokBotRecording).IsTrue();
        await Assert.That(vm.GrokBotMessage).IsEqualTo(PrivacySettingsViewModel.ManagedByOrganization);

        await vm.ToggleGrokBotAsync();
        await Assert.That(vm.GrokBotRecording).IsTrue();
        await Assert.That(ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root)).Profiles["work"].GrokBot).IsNull();
    });

    /// <summary>Only a managed false stops the offer; a user's own false is setup's question, not this page's.</summary>
    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public Task A_managed_import_ban_withholds_the_offer(bool managed, bool offered) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = await ImportRigAsync(Found(inRepos: 2, unmatched: 0));
        if (managed) Config.Manage("""{"profiles":{"work":{"import_past_sessions":false}}}""");
        else ConfigMutator.Mutate(Config.Root, c => c with { Profiles = new(c.Profiles) {
            ["work"] = c.Profiles["work"] with { ImportPastSessions = false }
        } });

        await rig.Vm.ToggleConnectionAsync(rig.Row);
        await rig.Vm.ImportOfferLookup;

        await Assert.That(rig.Row.OffersImport).IsEqualTo(offered);
        await Assert.That(rig.Cli.DiscoverCalls.Count).IsEqualTo(offered ? 1 : 0);
    });

    static ImportDiscoveryReport Found(int inRepos, int unmatched) =>
        new([new ImportDiscoveryRepo("acme", "app", inRepos, null, null)], unmatched, []);

    /// Settings with one Copilot row that installs and removals turn on and off, and whose imports are kept.
    sealed record ImportRig(HarnessesSettingsViewModel Vm, FakeKcapCli Cli, List<HistoryImportRun> Shown) : IDisposable {
        public HarnessSettingsRow Row => Vm.Rows[0];
        public void Dispose() => Vm.Dispose();
    }

    async Task<ImportRig> ImportRigAsync(ImportDiscoveryReport? found, bool wiredAtStart = false) {
        var wired = wiredAtStart;
        var cli = new FakeKcapCli {
            PluginInstallBehavior = (_, _) => { wired = true; return Task.FromResult(new ProcessResult(0, "", "", false)); },
            PluginRemoveBehavior = (_, _) => { wired = false; return Task.FromResult(new ProcessResult(0, "", "", false)); },
            DiscoverBehavior = _ => Task.FromResult(found),
        };
        var shown = new List<HistoryImportRun>();
        var vm = new HarnessesSettingsViewModel(Seed(), cli, _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(
                new Dictionary<HarnessId, DetectedAgent> { [HarnessId.Copilot] = new(true, true) }),
            isWired: _ => wired, showImport: shown.Add);
        await vm.RescanAsync();
        return new ImportRig(vm, cli, shown);
    }

    /// <summary>Turning recording on asks whether to import what the tool wrote before, counted by discovery for that
    /// tool alone, and Import runs every repository's whole history, private and untitled, into the shown banner.</summary>
    [Test]
    public Task Turning_recording_on_offers_the_earlier_chats_and_imports_them_privately() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = await ImportRigAsync(Found(inRepos: 3, unmatched: 1));

        await rig.Vm.ToggleConnectionAsync(rig.Row);
        await rig.Vm.ImportOfferLookup;

        await Assert.That(rig.Cli.DiscoverCalls.Single()).IsEquivalentTo(["--copilot"]);
        await Assert.That(rig.Row.ImportOffer).IsEqualTo("Import 4 earlier chats?");

        rig.Vm.ImportEarlierCommand.Execute(rig.Row).Subscribe();
        await rig.Shown.Single().Completion;

        await Assert.That(rig.Row.OffersImport).IsFalse();
        await Assert.That(rig.Shown.Single().Expected).IsEqualTo(4);
        await Assert.That(rig.Cli.ImportRequests.Single()).IsEqualTo(
            new ImportRequest(ImportScopeChoice.Everything, null, rig.Cli.ImportRequests.Single().VendorFlags, Private: true, SkipTitle: true));
        await Assert.That(rig.Cli.ImportRequests.Single().VendorFlags).IsEquivalentTo(["--copilot"]);
    });

    /// <summary>The offer appears only when a turn-on found something: not for nothing found, a failed discovery, or a
    /// change to a tool that was already recording.</summary>
    [Test]
    [Arguments(0, false)]
    [Arguments(-1, false)]
    [Arguments(2, true)]
    public Task No_offer_without_earlier_chats_or_a_turn_on(int found, bool wiredAtStart) => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = await ImportRigAsync(found < 0 ? null : Found(found, 0), wiredAtStart);

        if (wiredAtStart) await rig.Vm.ToggleToolsAsync(rig.Row);
        else await rig.Vm.ToggleConnectionAsync(rig.Row);
        await rig.Vm.ImportOfferLookup;

        await Assert.That(rig.Row.OffersImport).IsFalse();
        await Assert.That(rig.Row.ImportOffer).IsNull();
        await Assert.That(rig.Cli.DiscoverCalls.Count).IsEqualTo(wiredAtStart ? 0 : 1);
    });

    /// <summary>A look still running when the row changes again answers a turn-on that no longer stands, so its count
    /// never reaches the row.</summary>
    [Test]
    public Task A_superseded_lookup_never_offers() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = await ImportRigAsync(null);
        var first = new TaskCompletionSource<ImportDiscoveryReport?>();
        var answers = new Queue<Task<ImportDiscoveryReport?>>([first.Task, Task.FromResult<ImportDiscoveryReport?>(Found(0, 0))]);
        var asked = new TaskCompletionSource();
        rig.Cli.DiscoverBehavior = _ => {
            var answer = answers.Dequeue();
            asked.TrySetResult();
            return answer;
        };
        await rig.Vm.ToggleConnectionAsync(rig.Row);
        var stale = rig.Vm.ImportOfferLookup;
        // A look reads the profile off the UI thread before it asks, so the second look could ask first and take
        // the answer that is only given at the end.
        await asked.Task;
        await rig.Vm.ToggleConnectionAsync(rig.Row);
        await rig.Vm.ToggleConnectionAsync(rig.Row);
        await rig.Vm.ImportOfferLookup;
        first.SetResult(Found(5, 0));
        await stale;

        await Assert.That(rig.Cli.DiscoverCalls.Count).IsEqualTo(2);
        await Assert.That(rig.Row.OffersImport).IsFalse();
    });

    [Test]
    public Task Not_now_withdraws_the_offer_without_importing() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = await ImportRigAsync(Found(inRepos: 1, unmatched: 0));
        await rig.Vm.ToggleConnectionAsync(rig.Row);
        await rig.Vm.ImportOfferLookup;
        await Assert.That(rig.Row.ImportOffer).IsEqualTo("Import 1 earlier chat?");

        rig.Vm.DeclineImportCommand.Execute(rig.Row).Subscribe();
        rig.Vm.ImportEarlierCommand.Execute(rig.Row).Subscribe();

        await Assert.That(rig.Row.OffersImport).IsFalse();
        await Assert.That(rig.Shown).IsEmpty();
        await Assert.That(rig.Cli.ImportCallCount).IsEqualTo(0);
    });

    /// <summary>VS Code runs new hooks at once, so Copilot's message asks a restart only for its kcap tools and for a
    /// Copilot CLI session in a terminal; every other tool is told to restart.</summary>
    [Test]
    [Arguments(HarnessId.Copilot, true, true,
        "Setup completed. Chats in VS Code are stored now. Quit and reopen VS Code to give Copilot kcap's tools, and restart any Copilot CLI session running in a terminal.")]
    [Arguments(HarnessId.Copilot, true, false,
        "Setup completed. Chats in VS Code are stored now. Restart any Copilot CLI session running in a terminal.")]
    [Arguments(HarnessId.Copilot, false, true,
        "Setup completed. Quit and reopen VS Code to give Copilot kcap's tools, and restart any Copilot CLI session running in a terminal.")]
    [Arguments(HarnessId.Gemini, true, true, "Setup completed. Restart {0} to load the changes.")]
    public async Task The_completed_message_names_what_still_needs_a_restart(HarnessId id, bool record, bool tools, string expected) {
        var identity = HarnessRegistry.Identities.Single(h => h.Id == id);
        var row = new HarnessSettingsRow(identity, new DetectedAgent(true, true), false, false);

        await Assert.That(HarnessesSettingsViewModel.Completed(row, record, tools)).IsEqualTo(string.Format(System.Globalization.CultureInfo.InvariantCulture, expected, identity.Label));
    }

    [Test]
    public Task Switching_grok_bot_recording_reports_its_new_state() => AvaloniaSession.RunOnUiAsync(async () => {
        using var probe = new UsageProbe();
        using var vm = new HarnessesSettingsViewModel(Seed(), Substitute.For<IKcapCli>(),
            _ => Task.FromResult<IReadOnlyDictionary<HarnessId, DetectedAgent>>(new Dictionary<HarnessId, DetectedAgent>()),
            grokBotFound: () => true, usage: probe.Usage);
        await vm.RescanAsync();

        await vm.ToggleGrokBotAsync();
        await vm.ToggleGrokBotAsync();

        await Assert.That(probe.Values("settings_changed", "setting")).IsEquivalentTo(["grok_bot", "grok_bot"]);
        await Assert.That(probe.Values("settings_changed", "value")).IsEquivalentTo(["on", "off"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });
}

