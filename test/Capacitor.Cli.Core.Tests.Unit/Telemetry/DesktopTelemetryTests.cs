using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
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
        await telemetry.FlushAndClose();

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
        await telemetry.FlushAndClose();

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
        await telemetry.FlushAndClose();

        telemetry.Retarget("https://acme.kcap.ai", TelemetryEdition.Cloud, loggedIn: true);
        telemetry.Funnel.WorkspaceOffered();
        await telemetry.FlushAndClose();

        var before = sink.Events[^2].Properties;
        var after  = sink.Events[^1].Properties;
        await Assert.That(before["edition"]!.GetValue<string>()).IsEqualTo("none");
        await Assert.That(before["logged_in"]!.GetValue<bool>()).IsFalse();
        await Assert.That(before.ContainsKey("org")).IsFalse();
        await Assert.That(after["edition"]!.GetValue<string>()).IsEqualTo("cloud");
        await Assert.That(after["logged_in"]!.GetValue<bool>()).IsTrue();
        await Assert.That(after["org"]!.GetValue<string>()).IsEqualTo("acme");
    }

    [Test]
    public async Task An_eager_capture_returns_while_its_flush_is_still_in_flight() {
        var (telemetry, sink) = Start(new HeldSink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        await Task.Run(() => telemetry.CaptureNow(new FirstRunEvent())).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(await sink.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        sink.Release.SetResult(true);
    }

    /// <summary>The consent file is read off the caller's thread, the event keeps the time it was captured at, and
    /// the shutdown flush waits for an event captured just before it.</summary>
    [Test]
    public async Task An_eager_capture_reads_consent_off_the_caller_and_the_exit_flush_waits_for_it() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var callerThread = Environment.CurrentManagedThreadId;
        var inCall       = false;
        var readInCall   = false;
        var gate         = new ManualResetEventSlim();
        telemetry.AfterChoiceRead = () => {
            if (Volatile.Read(ref inCall) && Environment.CurrentManagedThreadId == callerThread) readInCall = true;
            gate.Wait(TimeSpan.FromSeconds(10));
        };

        Volatile.Write(ref inCall, true);
        telemetry.CaptureNow(new FirstRunEvent());
        Volatile.Write(ref inCall, false);
        var returned = DateTimeOffset.UtcNow;
        await Task.Delay(100);
        var exit = telemetry.FlushAndClose();
        gate.Set();
        await exit.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(sink.Names).Contains("first_run");
        await Assert.That(sink.Events[0].Timestamp).IsLessThanOrEqualTo(returned);
        await Assert.That(sink.Flushes).IsGreaterThan(0);
        await Assert.That(readInCall).IsFalse();
    }

    /// <summary>An event captured before an opt-out is dropped even when the opt-out and a later opt-in land
    /// before its background step runs.</summary>
    [Test]
    public async Task An_eager_capture_made_before_an_opt_out_is_dropped_after_an_opt_in() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold      = new ManualResetEventSlim();
        var blocked   = 0;
        telemetry.AfterChoiceRead = () => {
            if (Interlocked.Exchange(ref blocked, 1) == 1) return;
            firstRead.SetResult();
            hold.Wait(TimeSpan.FromSeconds(10));
        };
        telemetry.CaptureNow(new SetupEditionOfferedEvent());
        await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        telemetry.CaptureNow(new FirstRunEvent());

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        hold.Set();
        await telemetry.FlushAndClose();

        await Assert.That(sink.Names).DoesNotContain("first_run");
    }

    /// <summary>An event captured while the app is paused is never sent, even when an opt-in is saved before its
    /// background step; the opt-in resumes sending for the events captured after it.</summary>
    [Test]
    public async Task An_eager_capture_made_while_paused_is_dropped_and_the_next_one_resumes() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        TelemetryState.SetEnabled(false, Config.Root);
        telemetry.CaptureNow(new SetupEditionOfferedEvent());
        await telemetry.FlushAndClose();
        await Assert.That(telemetry.Paused).IsTrue();

        TelemetryState.SetEnabled(true, Config.Root);
        telemetry.CaptureNow(new FirstRunEvent());
        await telemetry.FlushAndClose();
        telemetry.CaptureNow(new SetupWorkspaceOfferedEvent());
        await telemetry.FlushAndClose();

        await Assert.That(sink.Names).IsEquivalentTo(new List<string> { "setup_workspace_offered" });
    }

    [Test]
    public async Task The_notice_is_due_once_and_acknowledging_it_records_the_first_run() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        await Assert.That(telemetry.NoticeDue(Config.Root)).IsTrue();
        telemetry.AcknowledgeNotice(Config.Root);
        telemetry.AcknowledgeNotice(Config.Root);
        await telemetry.FlushAndClose();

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

    /// <summary>Switching usage data off and on again in the running app is a pause: it sends again under the same
    /// device id, and nothing captured, queued or spooled before or during the pause goes out.</summary>
    [Test]
    public async Task Usage_data_switched_back_on_resumes_sending_under_the_same_device_id() {
        var handler   = new BatchHandler(HttpStatusCode.OK, HttpStatusCode.InternalServerError, HttpStatusCode.OK);
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, optOuts => new TelemetryClient(
            handler, TelemetrySpool.For(Config.Root), "phc_test", "https://phog.example", TimeProvider.System, optOuts,
            () => TelemetrySettings.Resolve(TelemetryState.PersistedEnabled(Config.Root), default).Enabled));
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var sentBefore = At(1);
        var spooled    = At(2);
        var paused     = At(3);
        var resumed    = At(4);

        telemetry.Capture(new FirstRunEvent(), sentBefore);
        await telemetry.FlushAndClose();
        telemetry.Capture(new FirstRunEvent(), spooled);
        await telemetry.FlushAndClose();

        telemetry.DiscardAndDisable();
        TelemetryState.SetEnabled(false, Config.Root);
        telemetry.Capture(new FirstRunEvent(), paused);
        await telemetry.FlushAndClose();

        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        telemetry.Capture(new FirstRunEvent(), resumed);
        await telemetry.FlushAndClose();

        await Assert.That(telemetry.Enabled).IsTrue();
        var (firstId, first) = handler.Batches[0];
        await Assert.That(first).IsEquivalentTo(new[] { sentBefore });
        // The resume also sends its own report of the switch, stamped now.
        var after = handler.Batches.Skip(2).ToList();
        var sent  = after.SelectMany(b => b.Events).ToList();
        await Assert.That(sent).Contains(resumed);
        await Assert.That(sent).DoesNotContain(spooled);
        await Assert.That(sent).DoesNotContain(paused);
        await Assert.That(after.Select(b => b.Id).Distinct().ToList()).IsEquivalentTo(new List<string> { firstId });
        await Assert.That(TelemetrySpool.For(Config.Root).DrainAll(0)).IsEmpty();
    }

    /// <summary>A flush in flight when usage data is switched off is cancelled and dropped, not spooled to go out
    /// with the report: the report is the only event posted after the switch.</summary>
    [Test]
    public async Task Switching_off_during_a_flush_posts_the_report_alone() {
        var handler   = new HoldingHandler();
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, optOuts => new TelemetryClient(
            handler, TelemetrySpool.For(Config.Root), "phc_test", "https://phog.example", TimeProvider.System, optOuts,
            () => TelemetrySettings.Resolve(TelemetryState.PersistedEnabled(Config.Root), default).Enabled));
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.Capture(new FirstRunEvent());
        var inFlight = telemetry.FlushAndClose();
        await handler.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings)).IsTrue();
        await inFlight.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitFor(() => handler.Snapshot().Count > 0);
        await Task.Delay(200);

        await Assert.That(handler.Snapshot()).IsEquivalentTo(new List<string[]> { new[] { "usage_data_switched" } });
        await Assert.That(TelemetrySpool.For(Config.Root).DrainAll(0)).IsEmpty();
    }

    /// <summary>Switching usage data off saves the opt-out, then sends that switch alone; nothing queued before it goes
    /// with it.</summary>
    [Test]
    public async Task Switching_off_saves_the_opt_out_and_sends_only_the_switch() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.Capture(new FirstRunEvent());

        await Assert.That(telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings)).IsTrue();

        await Assert.That(telemetry.Enabled).IsFalse();
        await Assert.That(TelemetryState.PersistedEnabled(Config.Root)).IsFalse();
        await WaitFor(() => sink.Sent.Count > 0);
        var sent = sink.Sent.Single().Events.Single();
        await Assert.That(sent.Name).IsEqualTo("usage_data_switched");
        await Assert.That(sent.Properties["state"]!.GetValue<string>()).IsEqualTo("off");
        await Assert.That(sent.Properties["via"]!.GetValue<string>()).IsEqualTo("desktop_settings");
    }

    /// <summary>Switching it back on is the first thing the resumed app sends, under the device id it sent under before.</summary>
    [Test]
    public async Task Switching_back_on_reports_the_switch_under_the_same_device_id() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopNotice);
        await WaitFor(() => sink.Sent.Count > 0);

        telemetry.OptIn(Config.Root, UsageDataVia.DesktopNotice);

        await WaitFor(() => sink.Sent.Count >= 2);
        await Assert.That(sink.Sent.Count).IsEqualTo(2);
        var (id, events) = sink.Sent[^1];
        await Assert.That(id).IsEqualTo(sink.Sent[0].DistinctId);
        await Assert.That(events.Select(e => e.Properties["state"]!.GetValue<string>()).ToList()).IsEquivalentTo(new List<string> { "on" });
    }

    /// <summary>An opt-in that ends no opt-out switches nothing, so it reports nothing.</summary>
    [Test]
    public async Task An_opt_in_while_already_on_reports_nothing() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        await telemetry.FlushAndClose();

        await Assert.That(sink.Names).DoesNotContain("usage_data_switched");
    }

    /// <summary>An opt-out already saved elsewhere leaves nothing to switch: the app stops without reporting.</summary>
    [Test]
    public async Task Switching_off_after_an_opt_out_saved_elsewhere_reports_nothing() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        TelemetryState.SetEnabled(false, Config.Root);

        telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings);
        await Task.Delay(100);

        await Assert.That(sink.Sent).IsEmpty();
        await Assert.That(telemetry.Enabled).IsFalse();
    }

    /// <summary>Under KCAP_TELEMETRY the saved choice decides nothing, so switching it off or on reports nothing;
    /// the opt-out still stops this process until the opt-in resumes it.</summary>
    [Test, NotInParallel]
    public async Task A_switch_the_environment_overrides_reports_nothing() {
        using var env = EnvScope.Exclusive("KCAP_TELEMETRY", "1");
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        await Assert.That(telemetry.Enabled).IsTrue();

        telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings);
        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        await telemetry.FlushAndClose();
        await Task.Delay(100);

        await Assert.That(sink.Names).DoesNotContain("usage_data_switched");
        await Assert.That(sink.Sent.SelectMany(f => f.Events)).IsEmpty();
    }

    /// <summary>An opt-out another process saves pauses the app, and an opt-in another process saves resumes it:
    /// the next capture is sent, under the same device id.</summary>
    [Test]
    public async Task An_opt_in_saved_elsewhere_resumes_an_app_an_opt_out_saved_elsewhere_paused() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var id = TelemetryDeviceId.ReadPersisted(Config.Root);

        TelemetryState.SetEnabled(false, Config.Root);
        telemetry.Funnel.EditionOffered();
        await telemetry.FlushAndClose();
        TelemetryState.SetEnabled(true, Config.Root);
        await telemetry.FlushAndClose();
        telemetry.Funnel.WorkspaceOffered();
        await telemetry.FlushAndClose();
        await telemetry.FlushAndClose();

        await Assert.That(telemetry.Enabled).IsTrue();
        var sent = sink.Sent.Where(f => f.Events.Count > 0).ToList();
        await Assert.That(sent.Select(f => f.DistinctId).Distinct().ToList()).IsEquivalentTo(new List<string?> { id });
        await Assert.That(sent.SelectMany(f => f.Events).Select(e => e.Name).ToList())
            .IsEquivalentTo(new List<string> { "setup_workspace_offered" });
    }

    /// <summary>An opt-out and an opt-in saved elsewhere between two touches still end what was queued before them:
    /// it is dropped, and what is captured after goes out under the same device id.</summary>
    [Test]
    public async Task An_opt_out_and_opt_in_saved_elsewhere_drop_what_was_queued_before_them() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var id = TelemetryDeviceId.ReadPersisted(Config.Root);
        telemetry.Capture(new SetupEditionOfferedEvent());

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        await telemetry.FlushAndClose();
        telemetry.Capture(new SetupWorkspaceOfferedEvent());
        await telemetry.FlushAndClose();

        await Assert.That(telemetry.Enabled).IsTrue();
        var sent = sink.Sent.Where(f => f.Events.Count > 0).ToList();
        await Assert.That(sent.SelectMany(f => f.Events).Select(e => e.Name).ToList())
            .IsEquivalentTo(new List<string> { "setup_workspace_offered" });
        await Assert.That(sent.Select(f => f.DistinctId).Distinct().ToList()).IsEquivalentTo(new List<string?> { id });
        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsEqualTo(id);
    }

    /// <summary>What an app waiting on a usage-data choice holds goes with an opt-in, but not across an opt-out
    /// saved before it: the opt-out ends the wait and drops what was held.</summary>
    [Test]
    public async Task An_opt_out_and_opt_in_saved_elsewhere_while_waiting_drop_what_was_held() {
        var sink      = new RecordingTelemetrySink();
        var telemetry = CliTelemetry.Start(
            TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl, UnsavedConsent.Pending),
            Config.Root, TimeProvider.System, () => sink);
        await Assert.That(telemetry.AwaitingChoice).IsTrue();
        telemetry.Capture(new SetupEditionOfferedEvent());

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        await telemetry.FlushAndClose();
        telemetry.Capture(new SetupWorkspaceOfferedEvent());
        await telemetry.FlushAndClose();

        await Assert.That(sink.Sent.SelectMany(f => f.Events).Select(e => e.Name).ToList())
            .IsEquivalentTo(new List<string> { "setup_workspace_offered" });
    }

    /// <summary>A desktop sink sends and spools nothing across an opt-out saved after it was built, even when an opt-in
    /// followed. What other processes spooled since is theirs and stays; only a choice saved off withdraws it all.</summary>
    [Test]
    public async Task A_sink_built_before_an_opt_out_sends_nothing_and_leaves_the_spool() {
        TelemetryState.SetEnabled(true, Config.Root);
        var handler = new BatchHandler();
        var built   = TelemetryState.Read(Config.Root).OptOuts!.Value;
        var consent = CliTelemetry.SinkConsent(Config.Root, default, built);
        var client  = new TelemetryClient(handler, TelemetrySpool.For(Config.Root), "phc_test", "https://phog.example", TimeProvider.System, built, consent);
        client.Enqueue(DesktopEvent(At(1)));

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        TelemetrySpool.For(Config.Root).Append([DesktopEvent(At(2))], SavedOptOuts);
        await client.FlushAsync("device-1", TimeSpan.FromSeconds(5));

        await Assert.That(handler.Batches).IsEmpty();
        await Assert.That(TelemetrySpool.For(Config.Root).DrainAll(SavedOptOuts).Select(e => e.Timestamp).ToList())
            .IsEquivalentTo(new List<DateTimeOffset> { At(2) });
        await Assert.That(consent()).IsNull();
        TelemetryState.SetEnabled(false, Config.Root);
        await Assert.That(consent()).IsFalse();
    }

    /// <summary>The app noticing an opt-out and an opt-in saved elsewhere drops only what it held itself: what other
    /// processes spooled after the opt-in goes out with its next flush.</summary>
    [Test]
    public async Task An_opt_out_and_opt_in_saved_elsewhere_leave_what_others_spooled_since() {
        var handler   = new BatchHandler();
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, optOuts => new TelemetryClient(
            handler, TelemetrySpool.For(Config.Root), "phc_test", "https://phog.example", TimeProvider.System, optOuts,
            CliTelemetry.SinkConsent(Config.Root, default, optOuts)));
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.Capture(new FirstRunEvent(), At(1));

        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);
        TelemetrySpool.For(Config.Root).Append([DesktopEvent(At(2))], SavedOptOuts);
        await telemetry.FlushAndClose();

        await Assert.That(handler.Batches.SelectMany(b => b.Events).ToList()).IsEquivalentTo(new List<DateTimeOffset> { At(2) });
    }

    /// <summary>An older build clears none of this build's spool on an opt-out: an app starting after it switched usage
    /// data off and on again sends nothing spooled before, and one running throughout sends nothing it held.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task What_was_held_across_an_older_builds_opt_out_is_not_sent(bool startedAfter) {
        TelemetryState.SetEnabled(true, Config.Root);
        if (startedAfter) {
            TelemetrySpool.For(Config.Root).Append([DesktopEvent(At(1))], 0);
            await File.WriteAllTextAsync(Config.Root.Path("telemetry.json"), """{"enabled":true,"notice_shown":true}""");
        }
        var handler   = new BatchHandler();
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, optOuts => new TelemetryClient(
            handler, TelemetrySpool.For(Config.Root), "phc_test", "https://phog.example", TimeProvider.System, optOuts,
            CliTelemetry.SinkConsent(Config.Root, default, optOuts)));
        if (!startedAfter) {
            telemetry.Capture(new FirstRunEvent(), At(1));
            await File.WriteAllTextAsync(Config.Root.Path("telemetry.json"), """{"enabled":true,"notice_shown":true}""");
        }

        telemetry.Capture(new FirstRunEvent(), At(2));
        await telemetry.FlushAndClose();

        await Assert.That(handler.Batches.SelectMany(b => b.Events).ToList()).IsEquivalentTo(new List<DateTimeOffset> { At(2) });
    }

    /// <summary>A sink that cannot be built when the app restarts across an opt-out saved elsewhere leaves the app as it
    /// was, so the next capture builds one rather than sending through the sink it dropped.</summary>
    [Test]
    public async Task A_restart_whose_sink_fails_to_build_is_retried_on_the_next_capture() {
        var handler   = new BatchHandler();
        var builds    = 0;
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, optOuts => ++builds == 2
            ? throw new IOException("disk full")
            : new TelemetryClient(handler, TelemetrySpool.For(Config.Root), "phc_test", "https://phog.example", TimeProvider.System,
                optOuts, CliTelemetry.SinkConsent(Config.Root, default, optOuts)));
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        TelemetryState.SetEnabled(false, Config.Root);
        TelemetryState.SetEnabled(true, Config.Root);

        telemetry.Capture(new FirstRunEvent(), At(1));
        telemetry.Capture(new FirstRunEvent(), At(2));
        await telemetry.FlushAndClose();

        await Assert.That(builds).IsEqualTo(3);
        await Assert.That(handler.Batches.SelectMany(b => b.Events).ToList()).IsEquivalentTo(new List<DateTimeOffset> { At(2) });
    }

    int SavedOptOuts => TelemetryState.Read(Config.Root).OptOuts!.Value;

    static TelemetryEvent DesktopEvent(DateTimeOffset at) => new("first_run", new JsonObject { ["source"] = "desktop" }, at);

    /// <summary>An app that was waiting on a choice when the user switched usage data off reports switching it back on:
    /// the opt-out ended the wait, though the device never sent an off report.</summary>
    [Test]
    public async Task Switching_on_after_switching_off_while_waiting_reports_the_switch_once() {
        var sink      = new RecordingTelemetrySink();
        var telemetry = CliTelemetry.Start(
            TelemetryStartup.ForDesktopApp(null, AuthEndpoints.DefaultSignupUrl, UnsavedConsent.Pending),
            Config.Root, TimeProvider.System, () => sink);
        await Assert.That(telemetry.AwaitingChoice).IsTrue();

        await Assert.That(telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings)).IsTrue();
        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        await WaitFor(() => sink.Sent.Count > 0);
        await Task.Delay(100);

        var switches = sink.Sent.SelectMany(f => f.Events).Where(e => e.Name == "usage_data_switched").ToList();
        await Assert.That(switches.Select(e => e.Properties["state"]!.GetValue<string>()).ToList())
            .IsEquivalentTo(new List<string> { "on" });
    }

    /// <summary>A capture that read an opt-out saved elsewhere does not stop the app after the user switched usage
    /// data back on in the meantime: the switch's report goes out and the app keeps sending.</summary>
    [Test]
    public async Task An_opt_out_read_before_the_user_switches_back_on_leaves_the_resumed_app_running() {
        var sinks     = new List<RecordingTelemetrySink>();
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, () => {
            var built = new RecordingTelemetrySink();
            sinks.Add(built);
            return built;
        });
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        TelemetryState.SetEnabled(false, Config.Root);
        telemetry.AfterChoiceRead = () => {
            telemetry.AfterChoiceRead = null;
            telemetry.Capture(new SetupEditionOfferedEvent());
            telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        };

        telemetry.Capture(new SetupWorkspaceOfferedEvent());
        await WaitFor(() => Sent().Contains("usage_data_switched"));
        telemetry.Capture(new FirstRunEvent());
        await telemetry.FlushAndClose();

        await Assert.That(telemetry.Enabled).IsTrue();
        await Assert.That(Sent()).IsEquivalentTo(new List<string> { "usage_data_switched", "first_run" });

        List<string> Sent() => [.. sinks.ToList().SelectMany(k => k.Sent).SelectMany(f => f.Events).Select(e => e.Name)];
    }

    /// <summary>Switching usage data on in the app ends an opt-out saved elsewhere that the app had not yet noticed, so
    /// it reports the switch; what it held from before the opt-out stays unsent.</summary>
    [Test]
    public async Task Switching_on_over_an_unnoticed_opt_out_saved_elsewhere_reports_the_switch() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        telemetry.Capture(new SetupEditionOfferedEvent());
        TelemetryState.SetEnabled(false, Config.Root);

        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        await WaitFor(() => sink.Sent.Count > 0);
        await telemetry.FlushAndClose();

        var sent = sink.Sent.SelectMany(f => f.Events).ToList();
        await Assert.That(sent.Select(e => e.Name).ToList()).IsEquivalentTo(new List<string> { "usage_data_switched" });
        await Assert.That(sent.Single().Properties["state"]!.GetValue<string>()).IsEqualTo("on");
    }

    /// <summary>An opt-out the app could not save stops it for the run: a choice that reads as on again does not undo it.</summary>
    [Test]
    public async Task An_opt_out_the_app_could_not_save_is_not_undone_by_the_saved_choice() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        var state = Config.Root.Path("telemetry.json");
        Directory.CreateDirectory(state);

        await Assert.That(telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings)).IsFalse();
        Directory.Delete(state);
        telemetry.Funnel.EditionOffered();
        await telemetry.FlushAndClose();
        await Task.Delay(100);

        await Assert.That(telemetry.Enabled).IsFalse();
        await Assert.That(sink.Events).IsEmpty();
        await Assert.That(sink.Sent).IsEmpty();
    }

    /// <summary>An opt-out the app could not save, made while an opt-out saved elsewhere had paused it, still stops it
    /// for the run: the earlier pause leaves nothing behind that a choice reading on again could resume.</summary>
    [Test]
    public async Task An_unsaved_opt_out_during_a_pause_is_not_undone_by_the_saved_choice() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);
        TelemetryState.SetEnabled(false, Config.Root);
        telemetry.Funnel.EditionOffered();
        await telemetry.FlushAndClose();
        var state = Config.Root.Path("telemetry.json");
        File.Delete(state);
        Directory.CreateDirectory(state);

        await Assert.That(telemetry.SwitchOff(Config.Root, UsageDataVia.DesktopSettings)).IsFalse();
        Directory.Delete(state);
        telemetry.Funnel.WorkspaceOffered();
        await telemetry.FlushAndClose();

        await Assert.That(telemetry.Enabled).IsFalse();
        await Assert.That(sink.Events).IsEmpty();
    }

    /// <summary>The app launched opted out builds no sink and mints no id until the user opts in, then sends at once,
    /// with what was added to every event while it was paused.</summary>
    [Test]
    public async Task An_app_launched_opted_out_sends_as_soon_as_usage_data_is_switched_on() {
        TelemetryState.SetEnabled(false, Config.Root);
        var sink  = new RecordingTelemetrySink();
        var built = 0;
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, () => { built++; return sink; });
        await Assert.That(telemetry.Enabled).IsFalse();
        telemetry.AddSharedProperty("one", 1);
        telemetry.AddSharedProperties(new JsonObject { ["two"] = 2 });
        telemetry.Retarget("https://acme.kcap.ai", TelemetryEdition.Cloud, loggedIn: true);
        telemetry.Funnel.EditionOffered();
        await telemetry.FlushAndClose();
        await Assert.That(built).IsEqualTo(0);
        await Assert.That(TelemetryDeviceId.ReadPersisted(Config.Root)).IsNull();

        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        telemetry.Funnel.WorkspaceOffered();
        await telemetry.FlushAndClose();
        await WaitFor(() => sink.Sent.SelectMany(f => f.Events).Count() >= 2);

        await Assert.That(built).IsEqualTo(1);
        var sent = sink.Sent.SelectMany(f => f.Events).ToList();
        await Assert.That(sent.Select(e => e.Name).ToList())
            .IsEquivalentTo(new List<string> { "usage_data_switched", "setup_workspace_offered" });
        var offered = sent.Single(e => e.Name == "setup_workspace_offered").Properties;
        await Assert.That(offered["one"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(offered["two"]!.GetValue<int>()).IsEqualTo(2);
        await Assert.That(offered["org"]!.GetValue<string>()).IsEqualTo("acme");
        await Assert.That(sink.Sent.Select(f => f.DistinctId).Distinct().Single()).IsEqualTo(TelemetryDeviceId.ReadPersisted(Config.Root));
    }

    /// <summary>A dev build or CI run that launches opted out stays off when the user opts in: the build decides, and
    /// only a relaunch can change it.</summary>
    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task An_opt_in_never_resumes_a_facade_the_build_keeps_off(bool devBuild, bool ci) {
        TelemetryState.SetEnabled(false, Config.Root);
        var sink      = new RecordingTelemetrySink();
        var telemetry = CliTelemetry.Start(Desktop, Config.Root, TimeProvider.System, () => sink, new TelemetryHost(devBuild, ci));

        telemetry.OptIn(Config.Root, UsageDataVia.DesktopSettings);
        telemetry.Capture(new FirstRunEvent());

        await Assert.That(telemetry.Enabled).IsFalse();
        await Assert.That(sink.Events).IsEmpty();
    }

    static async Task WaitFor(Func<bool> condition) {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
    }

    /// <summary>A device id deleted and minted again while the app runs is a different device to analytics; sending
    /// on under the old one would link the two, so the app stops instead.</summary>
    [Test]
    public async Task A_device_id_replaced_while_the_app_runs_stops_it_sending() {
        var (telemetry, sink) = Start(new RecordingTelemetrySink());
        TelemetryTestGuards.AssertEnabled("app", Config.Root, telemetry);

        File.Delete(Config.Root.Path("telemetry-device.json"));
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

    static DateTimeOffset At(int minute) => DateTimeOffset.UnixEpoch.AddMinutes(minute);

    /// <summary>Answers each batch with the next status, then OK, recording its distinct id and its events' timestamps.</summary>
    sealed class BatchHandler(params HttpStatusCode[] statuses) : HttpMessageHandler {
        public List<(string Id, DateTimeOffset[] Events)> Batches { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var batch = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["batch"]!.AsArray();
            Batches.Add((batch[0]!["properties"]!["distinct_id"]!.GetValue<string>(),
                [.. batch.Select(e => DateTimeOffset.Parse(e!["timestamp"]!.GetValue<string>(), CultureInfo.InvariantCulture))]));

            return new HttpResponseMessage(Batches.Count <= statuses.Length ? statuses[Batches.Count - 1] : HttpStatusCode.OK);
        }
    }

    /// <summary>Holds the first request until it is cancelled; records the event names of every later one.</summary>
    sealed class HoldingHandler : HttpMessageHandler {
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<string[]> _posted = [];

        public List<string[]> Snapshot() {
            lock (_posted) return [.. _posted];
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (Held.TrySetResult()) await Task.Delay(Timeout.Infinite, ct);

            var batch = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["batch"]!.AsArray();
            lock (_posted) _posted.Add([.. batch.Select(e => e!["event"]!.GetValue<string>())]);

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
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
