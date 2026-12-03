using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using System.Reactive.Threading.Tasks;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// <summary>The app's usage-data disclosure shows until it is acknowledged, and turning usage data off,
/// from the notice or from Settings, stops this process sending as well as later ones.</summary>
public class UsageDataSettingsTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    TelemetryProbe Desktop() {
        var probe = TelemetryProbe.Start(TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl), Config.Root);
        TelemetryTestGuards.AssertEnabled("app", Config.Root, probe.Telemetry);

        return probe;
    }

    [Test]
    public async Task Acknowledging_the_notice_hides_it_for_good() {
        var probe  = Desktop();
        var notice = new UsageDataNotice(probe.Telemetry, Config.Root);
        await Assert.That(notice.Visible).IsTrue();

        await notice.AcknowledgeCommand.Execute().ToTask();

        await Assert.That(notice.Visible).IsFalse();
        await Assert.That(new UsageDataNotice(probe.Telemetry, Config.Root).Visible).IsFalse();
    }

    [Test]
    public async Task Turning_it_off_from_the_notice_stops_this_process_and_persists() {
        var probe  = Desktop();
        var notice = new UsageDataNotice(probe.Telemetry, Config.Root);

        await notice.TurnOffCommand.Execute().ToTask();

        await Assert.That(notice.Visible).IsFalse();
        await Assert.That(probe.Telemetry.Enabled).IsFalse();
        await Assert.That(TelemetryState.PersistedEnabled(Config.Root) == false).IsTrue();
        await Assert.That(Switches(probe)).IsEquivalentTo(new List<string> { "off desktop_notice" });
    }

    /// The usage_data_switched reports sent, as "state via".
    static List<string> Switches(TelemetryProbe probe) => [
        .. probe.Sink.Sent.SelectMany(f => f.Events).Concat(probe.Events).Distinct()
            .Where(e => e.Name == "usage_data_switched")
            .Select(e => $"{e.Properties["state"]!.GetValue<string>()} {e.Properties["via"]!.GetValue<string>()}"),
    ];

    [Test]
    public async Task The_settings_switch_reads_and_writes_the_shared_flag() {
        var probe   = Desktop();
        var notice  = new UsageDataNotice(probe.Telemetry, Config.Root);
        var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, notice);
        await Assert.That(privacy.SendUsageData).IsTrue();

        privacy.SendUsageData = false;

        await Assert.That(probe.Telemetry.Enabled).IsFalse();
        await Assert.That(notice.Visible).IsFalse();
        await Assert.That(TelemetryState.PersistedEnabled(Config.Root) == false).IsTrue();

        privacy.SendUsageData = true;

        await Assert.That(TelemetryState.PersistedEnabled(Config.Root) == true).IsTrue();
        await Assert.That(probe.Telemetry.Enabled).IsTrue();
        await Assert.That(privacy.Hint).IsNull();
        await Assert.That(Switches(probe)).IsEquivalentTo(new List<string> { "off desktop_settings", "on desktop_settings" });
    }

    /// <summary>A facade that started opted out has nothing to resume, so the switch says the next launch sends.</summary>
    [Test]
    public async Task Turning_it_on_after_starting_opted_out_takes_effect_on_relaunch() {
        TelemetryState.SetEnabled(false, Config.Root);
        var probe = TelemetryProbe.Start(TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl), Config.Root);
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));

        privacy.SendUsageData = true;

        await Assert.That(probe.Telemetry.Enabled).IsFalse();
        await Assert.That(privacy.Hint).IsEqualTo(PrivacySettingsViewModel.TakesEffectOnRelaunch);
    }

    /// A choice that cannot be read sends nothing, so the switch shows it off rather than on.
    [Test]
    public async Task An_unreadable_choice_shows_the_switch_off() {
        var probe = Desktop();
        Unwritable();

        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));

        await Assert.That(privacy.SendUsageData).IsFalse();
    }

    [Test]
    public async Task Turning_it_off_from_the_notice_moves_an_open_settings_switch() {
        var probe   = Desktop();
        var notice  = new UsageDataNotice(probe.Telemetry, Config.Root);
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, notice);
        var changed = new List<string?>();
        privacy.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await notice.TurnOffCommand.Execute().ToTask();

        await Assert.That(privacy.SendUsageData).IsFalse();
        await Assert.That(changed).Contains(nameof(PrivacySettingsViewModel.SendUsageData));
    }

    /// <summary>A choice that cannot be written to disk still stops this process, and both surfaces say the
    /// next launch will send again rather than hiding as though it had been saved.</summary>
    [Test]
    public async Task An_opt_out_that_cannot_be_saved_stops_this_process_and_says_so() {
        var probe   = Desktop();
        var notice  = new UsageDataNotice(probe.Telemetry, Config.Root);
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, notice);
        Unwritable();

        privacy.SendUsageData = false;

        await Assert.That(probe.Telemetry.Enabled).IsFalse();
        await Assert.That(privacy.Hint).IsEqualTo(UsageDataNotice.NotSaved);
        await Assert.That(notice.Visible).IsTrue();
        await Assert.That(notice.Message).IsEqualTo(UsageDataNotice.NotSaved);
    }

    [Test]
    public async Task Turning_it_on_when_that_cannot_be_saved_leaves_the_switch_off() {
        var probe   = Desktop();
        var notice  = new UsageDataNotice(probe.Telemetry, Config.Root);
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, notice);
        privacy.SendUsageData = false;
        Unwritable();

        privacy.SendUsageData = true;

        await Assert.That(privacy.SendUsageData).IsFalse();
        await Assert.That(privacy.Hint).IsEqualTo(PrivacySettingsViewModel.CouldNotSave);
    }

    /// <summary>A dev build sends nothing whatever the switch says, so the switch is locked and says why.</summary>
    [Test, NotInParallel]
    public async Task A_dev_build_locks_the_switch_off_and_says_why() {
        using var noTel = EnvScope.Exclusive("KCAP_TELEMETRY", null);
        using var noDnt = EnvScope.Exclusive("DO_NOT_TRACK", null);
        var telemetry = CliTelemetry.Disabled(TimeProvider.System, host: new TelemetryHost(DevBuild: true, Ci: false));

        using var privacy = new PrivacySettingsViewModel(telemetry, Config.Root, new UsageDataNotice(telemetry, Config.Root));

        await Assert.That(privacy.SendUsageData).IsFalse();
        await Assert.That(privacy.Overridden).IsEqualTo(PrivacySettingsViewModel.DevBuildOff);
    }

    /// <summary>KCAP_TELEMETRY decides in a dev build or CI run, but unsetting it there locks the switch off rather than
    /// handing the choice to the tab, so the tab names the variable as the only way to send.</summary>
    [Test, NotInParallel]
    [Arguments(true, false, PrivacySettingsViewModel.DevBuildEnvOnly)]
    [Arguments(false, true, PrivacySettingsViewModel.CiEnvOnly)]
    public async Task Kcap_telemetry_in_a_dev_build_or_ci_says_it_is_the_only_way_to_send(bool devBuild, bool ci, string expected) {
        using var tel   = EnvScope.Exclusive("KCAP_TELEMETRY", "1");
        using var noDnt = EnvScope.Exclusive("DO_NOT_TRACK", null);
        var telemetry = CliTelemetry.Disabled(TimeProvider.System, host: new TelemetryHost(devBuild, ci));

        using var privacy = new PrivacySettingsViewModel(telemetry, Config.Root, new UsageDataNotice(telemetry, Config.Root));

        await Assert.That(privacy.Overridden).IsEqualTo(expected);
        await Assert.That(privacy.CanChange).IsFalse();
    }

    void Unwritable() {
        var path = Config.Root.Path("telemetry.json");
        if (File.Exists(path)) File.Delete(path);
        Directory.CreateDirectory(path);
    }
}
