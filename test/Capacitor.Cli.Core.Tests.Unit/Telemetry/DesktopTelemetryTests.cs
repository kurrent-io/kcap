using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

/// <summary>The desktop app reports under its own source, shows its disclosure on screen rather than on a
/// stderr nobody reads, and never blocks the UI thread on a flush.</summary>
public class DesktopTelemetryTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static TelemetryStartup Desktop => TelemetryStartup.ForDesktopApp(serverUrl: null, AuthEndpoints.DefaultSignupUrl);

    (CliTelemetry Telemetry, T Sink) Start<T>(T sink) where T : ITelemetrySink =>
        (CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, () => sink), sink);

    [Test]
    public async Task Events_are_labelled_with_the_desktop_source() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        telemetry.Funnel.EditionOffered();

        await Assert.That(sink.Events[^1].Properties["source"]!.GetValue<string>()).IsEqualTo("desktop");
    }

    [Test]
    public async Task Desktop_events_carry_edition_and_org_of_the_profiles_server() {
        var startup = TelemetryStartup.ForDesktopApp(
            "https://acme.kcap.ai", AuthEndpoints.DefaultSignupUrl, UnsavedConsent.Share, HostsSettings.DefaultTelemetry, TelemetryEdition.Cloud);
        var sink      = new RecordingTelemetrySink();
        var telemetry = CliTelemetry.Start(startup, Config.Root, TimeProvider.System, () => sink);
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        telemetry.Funnel.EditionOffered();

        var e = sink.Events[^1];
        await Assert.That(e.Properties["edition"]!.GetValue<string>()).IsEqualTo("cloud");
        await Assert.That(e.Properties["org"]!.GetValue<string>()).IsEqualTo("acme");
    }

    /// <summary>The app starts before a server is chosen; a server connected later re-targets what follows, and what was
    /// captured before keeps the values it was captured under.</summary>
    [Test]
    public async Task A_server_connected_after_start_retargets_later_events_only() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.AddSharedProperty("logged_in", false);
        telemetry.Funnel.EditionOffered();

        telemetry.Retarget("https://acme.kcap.ai", TelemetryEdition.Cloud, loggedIn: true);
        telemetry.Funnel.WorkspaceOffered();

        var before = sink.Events[^2].Properties;
        var after  = sink.Events[^1].Properties;
        await Assert.That(before["edition"]!.GetValue<string>()).IsEqualTo("none");
        await Assert.That(before["logged_in"]!.GetValue<bool>()).IsFalse();
        await Assert.That(before.ContainsKey("org")).IsFalse();
        await Assert.That(after["edition"]!.GetValue<string>()).IsEqualTo("cloud");
        await Assert.That(after["logged_in"]!.GetValue<bool>()).IsTrue();
        await Assert.That(after["org"]!.GetValue<string>()).IsEqualTo("acme");
        await Assert.That(after["$groups"]!["organization"]!.GetValue<string>()).IsEqualTo("acme");
    }

    [Test]
    public async Task An_eager_capture_returns_while_its_flush_is_still_in_flight() {
        var (telemetry, sink) = Start(new HeldSink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        await Task.Run(() => telemetry.CaptureNow(new FirstRunEvent())).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(await sink.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        sink.Release.SetResult(true);
    }

    [Test]
    public async Task The_notice_is_due_once_and_acknowledging_it_records_the_first_run() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        await Assert.That(telemetry.NoticeDue(Config.Root)).IsTrue();
        telemetry.AcknowledgeNotice(Config.Root);
        telemetry.AcknowledgeNotice(Config.Root);

        await Assert.That(telemetry.NoticeDue(Config.Root)).IsFalse();
        await Assert.That(sink.Names.Count(n => n == "first_run")).IsEqualTo(1);
    }

    /// <summary>The app can run several sign-ins in one process, and the join's loopback hop serves one
    /// return only, so the app mints no join key.</summary>
    [Test]
    public async Task The_desktop_facade_mints_no_join_key() {
        var (telemetry, _) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        await Assert.That(telemetry.Join.Current).IsNull();
    }

    /// <summary>The marker is saved before the event is queued, so the event ships straight away rather
    /// than waiting for a flush a killed app would never reach.</summary>
    [Test]
    public async Task Acknowledging_the_notice_ships_the_first_run_event_at_once() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        telemetry.AcknowledgeNotice(Config.Root);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (sink.Flushes == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Assert.That(sink.Flushes).IsGreaterThan(0);
    }

    /// <summary>The app outlives the commands run beside it, so `kcap config set telemetry off` stops it
    /// sending what it queued before the opt-out as well as anything after.</summary>
    [Test]
    public async Task An_opt_out_saved_while_the_app_runs_stops_it_sending() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.Capture(new FirstRunEvent());

        TelemetryState.SetEnabled(false, Config.Root);
        telemetry.Capture(new FirstRunEvent());
        await telemetry.FlushAndClose();

        await Assert.That(sink.Events).IsEmpty();
        await Assert.That(sink.Flushes).IsEqualTo(0);
        await Assert.That(telemetry.Enabled).IsFalse();
    }

    /// <summary>A saved file it cannot read may hold an opt-out, so nothing is sent on it; but a read that fails
    /// for a moment is not an opt-out, so sending resumes once the choice reads again.</summary>
    [Test]
    public async Task An_unreadable_saved_choice_sends_nothing_until_it_reads_again() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        await File.WriteAllTextAsync(Config.Root.Path("telemetry.json"), "{not json");
        telemetry.Capture(new SetupEditionOfferedEvent());
        await Assert.That(sink.Events).IsEmpty();
        await Assert.That(telemetry.Enabled).IsTrue();

        TelemetryState.SetEnabled(true, Config.Root);
        telemetry.Capture(new SetupWorkspaceOfferedEvent());
        await Assert.That(sink.Events.Select(e => e.Name).ToList()).IsEquivalentTo(new List<string> { "setup_workspace_offered" });
    }

    /// <summary>An opt-out and an opt-in made elsewhere between two captures replace the device id; sending on
    /// under the old one would link the two sides of the opt-out, so the app stops instead.</summary>
    [Test]
    public async Task A_device_id_replaced_while_the_app_runs_stops_it_sending() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        TelemetryDeviceId.GetOrCreate(Config.Root);
        telemetry.Capture(new FirstRunEvent());

        await Assert.That(sink.Events).IsEmpty();
        await Assert.That(telemetry.Enabled).IsFalse();
        // The spool now holds what the CLI queued under the new id; this stop is this process's own.
        await Assert.That(sink.Abandoned).IsTrue();
        await Assert.That(sink.Discarded).IsFalse();
    }

    /// <summary>A device id that cannot be read just now is not a replaced one: nothing is sent on it, but the app
    /// keeps sending once it reads again.</summary>
    [Test]
    public async Task An_unreadable_device_id_sends_nothing_until_it_reads_again() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var path = Config.Root.Path("telemetry-device.json");
        var saved = await File.ReadAllTextAsync(path);

        await File.WriteAllTextAsync(path, "{not json");
        telemetry.Capture(new SetupEditionOfferedEvent());
        await Assert.That(telemetry.Enabled).IsTrue();

        await File.WriteAllTextAsync(path, saved);
        telemetry.Capture(new SetupWorkspaceOfferedEvent());
        await Assert.That(sink.Events.Select(e => e.Name).ToList()).IsEquivalentTo(new List<string> { "setup_workspace_offered" });
    }

    /// <summary>The once-per-device event goes only with the marker that says it went. A file that cannot be read
    /// may hold an opt-out, so it shows no notice either, rather than one on every launch.</summary>
    [Test]
    public async Task An_acknowledgement_that_cannot_be_saved_sends_no_first_run() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        Directory.CreateDirectory(Config.Root.Path("telemetry.json"));

        telemetry.AcknowledgeNotice(Config.Root);

        await Assert.That(sink.Names).DoesNotContain("first_run");
        await Assert.That(telemetry.NoticeDue(Config.Root)).IsFalse();
    }

    [Test]
    public async Task The_console_announcement_never_runs_for_the_desktop_app() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        telemetry.Announce(Config.Root);

        await Assert.That(sink.Names).DoesNotContain("first_run");
        await Assert.That(telemetry.NoticeDue(Config.Root)).IsTrue();
    }

    sealed class HeldSink : ITelemetrySink {
        public readonly TaskCompletionSource<bool> FlushStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release      = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Enqueue(TelemetryEvent e) { }
        public void Discard() { }

        public Task<bool> FlushAsync(string distinctId, TimeSpan budget) {
            FlushStarted.TrySetResult(true);

            return Release.Task;
        }
    }
}
