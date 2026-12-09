using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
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
        await Assert.That(await Switches(probe, 1)).IsEquivalentTo(new List<string> { "off desktop_notice" });
    }

    /// The usage_data_switched reports sent, as "state via", once <paramref name="count"/> are in or the wait runs out.
    internal static async Task<List<string>> Switches(TelemetryProbe probe, int count) {
        List<string> Sent() => [
            .. probe.Sink.Sent.SelectMany(f => f.Events)
                .Where(e => e.Name == "usage_data_switched")
                .Select(e => $"{e.Properties["state"]!.GetValue<string>()} {e.Properties["via"]!.GetValue<string>()}"),
        ];

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Sent().Count < count && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(50);

        return Sent();
    }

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
        await Assert.That(await Switches(probe, 2)).IsEquivalentTo(new List<string> { "off desktop_settings", "on desktop_settings" });
    }

    /// <summary>An app launched opted out starts sending as soon as the switch goes on.</summary>
    [Test]
    public async Task Turning_it_on_after_launching_opted_out_sends_at_once() {
        TelemetryState.SetEnabled(false, Config.Root);
        var probe = TelemetryProbe.Start(TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl), Config.Root);
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));
        await Assert.That(privacy.SendUsageData).IsFalse();

        privacy.SendUsageData = true;

        await Assert.That(probe.Telemetry.Enabled).IsTrue();
        await Assert.That(privacy.Hint).IsNull();
        await Assert.That(await Switches(probe, 1)).IsEquivalentTo(new List<string> { "on desktop_settings" });
    }

    /// <summary>Turning usage data back on while the app keeps capturing on other threads: the `on` report is the
    /// first event sent after the switch, never skipped by a capture that resumes the app first.</summary>
    [Test]
    public async Task Turning_it_back_on_reports_the_switch_before_anything_captured_meanwhile() {
        var probe  = Desktop();
        var notice = new UsageDataNotice(probe.Telemetry, Config.Root);
        await Assert.That(notice.TurnOff()).IsTrue();
        await Switches(probe, 1);

        using var stop = new CancellationTokenSource();
        var capturing = Task.Run(() => {
            while (!stop.IsCancellationRequested) probe.Funnel.WorkspaceOffered();
        });
        bool turnedOn;
        try {
            await Task.Delay(50);
            turnedOn = notice.TurnOn(UsageDataVia.DesktopNotice);
            await Task.Delay(50);
        } finally {
            await stop.CancelAsync();
            await capturing;
        }
        await Assert.That(turnedOn).IsTrue();
        await probe.Telemetry.FlushAndClose();

        var after = probe.Sink.Sent.Skip(1).SelectMany(f => f.Events).ToList();
        await Assert.That(after).IsNotEmpty();
        await Assert.That(after[0].Name).IsEqualTo("usage_data_switched");
        await Assert.That(after.Count(e => e.Name == "usage_data_switched")).IsEqualTo(1);
    }

    /// <summary>Turning usage data on from the Privacy tab after launching opted out shows the disclosure as seen:
    /// the notice is marked shown and <c>first_run</c> goes out after the `on` report.</summary>
    [Test]
    public async Task Turning_it_on_after_launching_opted_out_acknowledges_the_notice() {
        TelemetryState.SetEnabled(false, Config.Root);
        var probe = TelemetryProbe.Start(TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl), Config.Root);
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));

        privacy.SendUsageData = true;
        await Switches(probe, 1);
        await probe.Telemetry.FlushAndClose();

        await Assert.That(TelemetryState.Read(Config.Root).NoticeShown).IsTrue();
        await Assert.That(probe.Sink.Sent.SelectMany(f => f.Events).Select(e => e.Name).ToList())
            .IsEquivalentTo(new List<string> { "usage_data_switched", "first_run" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>`kcap config set telemetry on` run while the app is paused by an opt-out resumes it, and the Privacy
    /// tab opened then shows usage data on.</summary>
    [Test]
    public async Task An_opt_in_saved_by_the_cli_resumes_the_app_and_the_tab_shows_it() {
        var probe = Desktop();
        TelemetryState.SetEnabled(false, Config.Root);
        probe.Funnel.EditionOffered();
        await probe.Telemetry.FlushAndClose();
        await Assert.That(probe.Telemetry.Enabled).IsFalse();

        TelemetryState.SetEnabled(true, Config.Root);
        await probe.Telemetry.FlushAndClose();
        probe.Funnel.WorkspaceOffered();
        await probe.Telemetry.FlushAndClose();
        using var privacy = new PrivacySettingsViewModel(probe.Telemetry, Config.Root, new UsageDataNotice(probe.Telemetry, Config.Root));

        await Assert.That(probe.Telemetry.Enabled).IsTrue();
        await Assert.That(probe.Names).IsEquivalentTo(new List<string> { "setup_workspace_offered" });
        await Assert.That(privacy.SendUsageData).IsTrue();
        await Assert.That(privacy.Hint).IsNull();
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

    /// <summary>A dev build or CI run sends nothing whatever the switch says, so the switch is locked off. Only kcap's own
    /// developers and CI meet this, so the tab adds no note about it.</summary>
    [Test, NotInParallel]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task A_dev_build_or_ci_run_locks_the_switch_off(bool devBuild, bool ci) {
        using var noTel = EnvScope.Exclusive("KCAP_TELEMETRY", null);
        using var noDnt = EnvScope.Exclusive("DO_NOT_TRACK", null);
        var telemetry = CliTelemetry.Disabled(TimeProvider.System, host: new TelemetryHost(devBuild, ci));

        using var privacy = new PrivacySettingsViewModel(telemetry, Config.Root, new UsageDataNotice(telemetry, Config.Root));

        await Assert.That(privacy.SendUsageData).IsFalse();
        await Assert.That(privacy.CanChange).IsFalse();
        await Assert.That(privacy.Overridden).IsNull();
    }

    /// <summary>KCAP_TELEMETRY decides in a dev build or CI run, but unsetting it there locks the switch off rather than
    /// handing the choice to the tab, so the tab names the variable without offering to choose here.</summary>
    [Test, NotInParallel]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Kcap_telemetry_in_a_dev_build_or_ci_names_the_variable(bool devBuild, bool ci) {
        using var tel   = EnvScope.Exclusive("KCAP_TELEMETRY", "1");
        using var noDnt = EnvScope.Exclusive("DO_NOT_TRACK", null);
        var telemetry = CliTelemetry.Disabled(TimeProvider.System, host: new TelemetryHost(devBuild, ci));

        using var privacy = new PrivacySettingsViewModel(telemetry, Config.Root, new UsageDataNotice(telemetry, Config.Root));

        await Assert.That(privacy.Overridden).IsEqualTo(PrivacySettingsViewModel.DevOrCiEnvOnly);
        await Assert.That(privacy.CanChange).IsFalse();
    }

    void Unwritable() {
        var path = Config.Root.Path("telemetry.json");
        if (File.Exists(path)) File.Delete(path);
        Directory.CreateDirectory(path);
    }
}
