using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// <c>kcap update</c> on a script install reads the installer's channel manifest instead of npm,
/// installs the newer release itself and then runs the NEW binary's <c>kcap refresh</c>.
/// </summary>
// Bare: the command writes to Console.
[NotInParallel]
public class UpdateCommandScriptInstallTests : IDisposable {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    ServiceProvider? _sp;

    public void Dispose() => _sp?.Dispose();

    UpdateCommand Command(ScriptReleaseFixture f, List<string> refreshed, Func<string, int>? refreshExit = null,
            int upgradeExit = LocalUpgradeCommand.NotInstalled, ProfileContext? context = null) {
        var profiles = context ?? Resolutions.Of(new Profile(), "script-update", null);
        var services = new ServiceCollection();
        services.AddSingleton(Config.Root);
        services.AddSingleton(profiles);
        services.AddSingleton(new CapacitorServer("", Config.Root, profiles));
        services.AddCapacitorHttp(ProfileOverrides.None, MachineAuth.None);
        _sp = services.BuildServiceProvider();

        var releases = f.Client();

        return new UpdateCommand(
            Config.Root, profiles, new NpmRegistryClient(new HttpClient { BaseAddress = new Uri("http://127.0.0.1:9/") }),
            _sp.GetRequiredService<CapacitorServer>(), _sp.GetRequiredService<ICapacitorHttpClient>(), TimeProvider.System,
            releases, new ScriptUpdater(releases), InstallKind.Script) {
            ScriptLayout = f.Layout,
            Rid          = ScriptReleaseFixture.Rid,
            RunRefresh      = exe => { refreshed.Add($"refresh:{exe}"); return Task.FromResult(refreshExit?.Invoke(exe) ?? 0); },
            RunLocalUpgrade = exe => { refreshed.Add($"local upgrade:{exe}"); return Task.FromResult(upgradeExit); },
        };
    }

    [Test]
    [Arguments(false, LocalUpgradeCommand.Upgraded, 0)]
    [Arguments(false, LocalUpgradeCommand.NotPublished, 0)]
    [Arguments(false, LocalUpgradeCommand.Failed, 1)]
    [Arguments(true, LocalUpgradeCommand.Failed, 0)]
    public async Task A_current_cli_retries_the_local_stack_unless_only_checking(bool checkOnly, int upgradeExit, int expectedExit) {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.Publish(CapacitorVersion.CurrentDisplay());
        var calls = new List<string>();
        using var output = ConsoleOutput.StartFullCapture();

        var exit = await Command(f, calls, upgradeExit: upgradeExit).HandleAsync(checkOnly ? ["--check"] : []);

        await Assert.That(exit).IsEqualTo(expectedExit);
        await Assert.That(calls).IsEquivalentTo(checkOnly ? [] : new[] { $"local upgrade:{f.Layout.CurrentBin("kcap")}" });
        await Assert.That(f.CurrentTarget).IsEqualTo("versions/1.0.0");
    }

    [Test]
    public async Task A_newer_channel_release_is_installed_and_refreshed_by_the_new_binary() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.Publish("999.0.0");
        var refreshed = new List<string>();

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, refreshed).HandleAsync([]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(f.CurrentTarget).IsEqualTo("versions/999.0.0");
        await Assert.That(refreshed).IsEquivalentTo([$"refresh:{f.Layout.CurrentBin("kcap")}", $"local upgrade:{f.Layout.CurrentBin("kcap")}"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(f.Requests).Contains("/download/cli/channels/latest.json");
        await Assert.That(output.GetCapturedOutput()).Contains("kcap updated to 999.0.0.");
    }

    /// <summary>The CLI is updated either way; the exit says the stack did not follow it.</summary>
    [Test]
    [Arguments(LocalUpgradeCommand.Upgraded, 0)]
    [Arguments(LocalUpgradeCommand.NotPublished, 0)]
    [Arguments(LocalUpgradeCommand.Failed, 1)]
    [Arguments(LocalUpgradeCommand.FailedAfterSwitch, 1)]
    public async Task A_failed_local_upgrade_fails_the_update(int upgradeExit, int exit) {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.Publish("999.0.0");

        using var output = ConsoleOutput.StartFullCapture();

        await Assert.That(await Command(f, [], upgradeExit: upgradeExit).HandleAsync([])).IsEqualTo(exit);
        await Assert.That(f.CurrentTarget).IsEqualTo("versions/999.0.0");
    }

    /// <summary>An install from the beta channel keeps updating from it while the profile names none.</summary>
    [Test]
    public async Task The_channel_the_install_recorded_is_the_default() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.RecordChannel("beta");
        f.Publish("999.0.0", channel: "beta");

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, []).HandleAsync(["--check"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(f.Requests).Contains("/download/cli/channels/beta.json");
        await Assert.That(f.Requests).DoesNotContain("/download/cli/channels/latest.json");
    }

    [Test]
    public async Task An_explicit_stable_flag_overrides_the_recorded_channel() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.RecordChannel("beta");
        f.Publish("999.0.0");

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, []).HandleAsync(["--check", "--stable"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(f.Requests).Contains("/download/cli/channels/latest.json");
    }

    /// <summary>A check installs nothing, so it reports the channel it was asked about and switches nothing:
    /// the marker stays the install's, and no config is written.</summary>
    [Test]
    public async Task A_check_reports_the_asked_channel_without_switching_the_installs() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.RecordChannel("latest");
        f.Publish("1.0.0", channel: "beta");
        var marker = File.ReadAllBytes(f.Layout.Marker);

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, []).HandleAsync(["--check", "--beta"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output.GetCapturedOutput()).Contains("\"channel\":\"beta\"");
        await Assert.That(output.GetCapturedOutput()).Contains("\"install_tag\":\"beta\"");
        await Assert.That(f.Layout.RecordedChannel()).IsEqualTo("latest");
        await Assert.That(File.ReadAllBytes(f.Layout.Marker)).IsEquivalentTo(marker);
        await Assert.That(File.Exists(AppConfig.GetConfigPath(Config.Root))).IsFalse();
    }

    /// <summary>What the npm launcher's probe asks for: npm installs the version itself, so this run is the only
    /// one that can record the channel the install goes on tracking.</summary>
    [Test]
    public async Task A_check_that_asks_for_it_records_the_channel_the_launcher_installs() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.RecordChannel("latest");
        f.Publish("999.0.0", channel: "beta");

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, []).HandleAsync(["--check", "--beta", UpdateCommand.SaveChannelFlag]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output.GetCapturedOutput()).Contains("\"channel\":\"beta\"");
        await Assert.That(f.Layout.RecordedChannel()).IsEqualTo("beta");
    }

    /// <summary>A run that installs switches both: the marker the installer reads, and the profile the
    /// non-script surfaces read.</summary>
    [Test]
    public async Task An_install_switch_writes_the_marker_and_the_profile() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.RecordChannel("latest");
        f.Publish("999.0.0", channel: "beta");
        await ConfigMutator.MutateAsync(Config.Root, c => c with {
            ActiveProfile = "script-update",
            Profiles = new Dictionary<string, Profile>(c.Profiles) { ["script-update"] = new() },
        });
        var seeded   = await AppConfig.LoadProfileConfig(Config.Root);
        var context  = new ProfileContext(new ResolvedProfile(null, "script-update", seeded.Profiles["script-update"], null), seeded);

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, [], context: context).HandleAsync(["--beta"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(f.Layout.RecordedChannel()).IsEqualTo("beta");
        await Assert.That((await AppConfig.LoadProfileConfig(Config.Root)).Profiles["script-update"].UpdateChannel).IsEqualTo("beta");
    }

    [Test]
    public async Task The_check_reads_the_channel_manifest_not_npm() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.Publish("999.0.0");

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, []).HandleAsync(["--check"]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output.GetCapturedOutput()).Contains("\"latest\":\"999.0.0\"");
        await Assert.That(f.CurrentTarget).IsEqualTo("versions/1.0.0");
    }

    /// <summary>A failed verification is a failed update, and no refresh runs against a binary that was
    /// never installed.</summary>
    [Test]
    public async Task A_checksum_mismatch_fails_the_update_and_refreshes_nothing() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.Publish("999.0.0", manifestSha: new string('b', 64));
        var refreshed = new List<string>();

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, refreshed).HandleAsync([]);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(output.GetCapturedError()).Contains("Checksum mismatch");
        await Assert.That(refreshed).IsEmpty();
        await Assert.That(f.CurrentTarget).IsEqualTo("versions/1.0.0");
    }

    /// <summary>The binary is in place once the switch happened; a refresh that fails says how to retry.</summary>
    [Test]
    public async Task A_failed_refresh_still_reports_the_update() {
        Skip.When(OperatingSystem.IsWindows(), "the fixture's current is a symlink");
        using var f = new ScriptReleaseFixture();
        f.Publish("999.0.0");

        using var output = ConsoleOutput.StartFullCapture();
        var exit = await Command(f, [], _ => 1).HandleAsync([]);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output.GetCapturedError()).Contains("Run `kcap refresh` to retry");
    }

    /// <summary>Only a Windows daemon can predate the update watch, and a service still on the npm binary is
    /// never moved by a script update, so the notice names the reinstall.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_daemon_notice_names_what_a_script_update_does_not_restart(bool windows) {
        var notice = UpdateCommand.ScriptDaemonNotice(windows);

        await Assert.That(notice.Contains("needs `kcap daemon restart` once", StringComparison.Ordinal)).IsEqualTo(windows);
        await Assert.That(notice).Contains("`kcap daemon service install --replace --verify`");
    }
}
