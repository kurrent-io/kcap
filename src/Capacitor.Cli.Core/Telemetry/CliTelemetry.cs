using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// The only telemetry surface call sites touch. Every method swallows every exception:
/// an exception escaping to the NativeAOT runtime aborts the process (see Program.cs), so a
/// telemetry bug must never become a crash-on-every-command regression.
///
/// <para>One facade per process entry, constructed by <see cref="Start(TelemetryStartup, ConfigRoot, TimeProvider)"/> and injected. A process
/// that starts a second one — an MCP server re-deriving its startup under the reportable
/// <c>mcp-server</c> pseudo-command — passes the same <see cref="TelemetryStartup"/> forward, so
/// suppression and the resolved server travel as values rather than as state the first facade left
/// behind.</para>
/// </summary>
public sealed class CliTelemetry {
    const string Token    = "phc_BgBXsLAtVPJysrJ4ALb2GJy2TR2fXVAT25uFuyNakHRd";

    static readonly TimeSpan FlushBudget = TimeSpan.FromSeconds(1.5);

    volatile ITelemetrySink _sink;
    // Desktop only: an opt-out latches a sink shut, so a resume ships through a fresh one.
    readonly Func<int, ITelemetrySink>? _newSink;
    readonly object         _sinkGate = new();
    // Paused by a saved opt-out, so a saved opt-in from any process resumes it; not by one this app could not save.
    volatile bool           _resumeOnSavedOptIn;
    readonly TimeProvider   _time;
    readonly string         _command;
    // Null while the run waits on a usage-data choice: minting it would save telemetry state nobody consented to.
    volatile string?        _deviceId;
    // Whether the id came off disk: an in-memory fallback id has no file to be replaced.
    bool                    _deviceIdSaved;
    readonly object         _deviceIdGate = new();
    string?                     _orgGroup;
    readonly StrongBox<string?> _serverUrl   = new();
    readonly StrongBox<string?> _profileName = new();
    TelemetryEdition            _edition;
    readonly bool           _debug;
    readonly bool           _desktop;
    // Desktop only: the latest eager capture-and-flush, each chained onto the one before so they run in order.
    Task                    _pendingEager = Task.CompletedTask;
    // Guards only _pendingEager and is never held across I/O, so a desktop caller cannot wait on a consent read.
    readonly object         _eagerGate = new();

    /// <summary>Set for the desktop app only, which outlives the commands run beside it: an opt-out a
    /// command saves must stop it too, so it re-reads the saved choice before it queues or ships.</summary>
    readonly ConfigRoot?    _config;

    /// <summary>Where a choice saved while this run waits is read from.</summary>
    readonly ConfigRoot?    _root;

    volatile UnsavedConsent _unsaved;

    /// <summary>No choice was saved when the run began and none has been made in it, so the local edition still asks.</summary>
    volatile bool           _choiceOpen;

    /// <summary>The saved opt-out count the live sink was built under: a change is an opt-out seen, even with an opt-in
    /// saved after it.</summary>
    volatile int            _optOuts;

    /// <summary>Completes once every eager capture so far has been queued and flushed; lets a test read what the desktop sent.</summary>
    internal Task SettleEagerCaptures() {
        lock (_eagerGate) return _pendingEager;
    }

    /// <summary>Runs between reading the saved choice and acting on it; lets a test land a switch in that window.</summary>
    internal Action?        AfterChoiceRead;

    /// <summary>
    /// Guards <see cref="_shared"/>, which is written after construction as well as during it: the
    /// loopback browser's background wait merges the returned web identity whenever the browser
    /// comes back, and that moment coincides with the foreground funnel by design, since sign-in
    /// reports completion immediately after the browser call returns.
    /// <para>Unsynchronised, an insert during a capture's read faults the read, the exception is
    /// swallowed on the way out (telemetry must never throw), and the event silently never
    /// appears. Reproduced, and it takes the event the feature exists to measure.</para>
    /// </summary>
    readonly object _sharedGate = new();

    readonly JsonObject _shared;

    CliTelemetry(
            ITelemetrySink sink, string command, bool enabled, string? deviceId, string? orgGroup,
            bool debug, string signupUrl, JsonObject shared, TimeProvider time, ConfigRoot? desktopConfig = null,
            UnsavedConsent unsaved = UnsavedConsent.Share, ConfigRoot? root = null, TelemetryHost host = default,
            string endpoint = HostsSettings.DefaultTelemetry, TelemetryEdition edition = TelemetryEdition.None,
            Func<int, ITelemetrySink>? newSink = null, StrongBox<string?>? serverUrl = null,
            StrongBox<string?>? profileName = null) {
        Host      = host;
        Endpoint  = endpoint;
        _edition  = edition;
        _desktop  = desktopConfig is not null;
        _config   = desktopConfig;
        _root     = root;
        _unsaved  = unsaved;
        _choiceOpen = unsaved == UnsavedConsent.Pending;
        _sink     = sink;
        _newSink  = desktopConfig is null ? null : newSink;
        _time     = time;
        _command  = command;
        _deviceIdSaved = desktopConfig is not null && deviceId is not null && TelemetryDeviceId.ReadPersisted(desktopConfig) == deviceId;
        _deviceId = deviceId;
        _orgGroup = orgGroup;
        if (serverUrl is not null) _serverUrl = serverUrl;
        if (profileName is not null) _profileName = profileName;
        _debug    = debug;
        _shared   = shared;
        Enabled   = enabled;
        Join      = new SetupJoin(this, signupUrl);
        Funnel    = new SetupFunnel(this, time);
    }

    public bool Enabled { get; private set; }

    /// <summary>Off for now, but resumes when the saved choice and the environment allow; the desktop app only.</summary>
    public bool Paused => !Enabled && CanResume;

    /// <summary>The PostHog host this run sends to.</summary>
    public string Endpoint { get; }

    /// <summary>The org events captured now carry, if any.</summary>
    public string? Org {
        get { lock (_sharedGate) return _orgGroup; }
    }

    /// <summary>The edition events captured now carry.</summary>
    public TelemetryEdition Edition {
        get { lock (_sharedGate) return _edition; }
    }

    /// <summary>The build and environment this run resolved its choice against.</summary>
    public TelemetryHost Host { get; }

    /// <summary>What this run makes of a choice nobody saved.</summary>
    public UnsavedConsent Unsaved => _unsaved;

    /// <summary>Live but holding what it captures, unsent, until a choice is saved or the cloud edition is chosen.</summary>
    public bool AwaitingChoice => Enabled && _unsaved == UnsavedConsent.Pending;

    /// <summary>The correlation key for this run, minted for the interactive auth commands.</summary>
    public SetupJoin Join { get; }

    /// <summary>The signup funnel's event vocabulary, for the setup and login lanes.</summary>
    public SetupFunnel Funnel { get; }

    /// <summary>A facade that is off: nothing resolved, nothing minted, nothing captured.</summary>
    /// <param name="unsaved">The run's policy, for a caller that reports it; one that is off holds nothing for later,
    /// so a pending run reads as withheld.</param>
    public static CliTelemetry Disabled(
            TimeProvider time, UnsavedConsent unsaved = UnsavedConsent.Share, TelemetryHost host = default) =>
        new(new NullTelemetrySink(), command: "", enabled: false, deviceId: null, orgGroup: null,
            debug: false, AuthEndpoints.DefaultSignupUrl, new JsonObject(), time,
            unsaved: unsaved == UnsavedConsent.Pending ? UnsavedConsent.Withhold : unsaved, host: host);

    /// <summary>
    /// Resolves the opt-out decision, mints the device id unless the run waits on a choice, and builds the shared property bag,
    /// returning a facade that is either live or <see cref="Disabled"/>.
    ///
    /// <para>Reaches no console and captures nothing: the one-time privacy notice and
    /// <c>first_run</c> belong to <see cref="Announce"/>, which the caller invokes once the
    /// shared bag is complete. Keeping them apart is what lets a container resolve this without
    /// printing a disclosure or consuming a once-per-device marker.</para>
    /// </summary>
    public static CliTelemetry Start(TelemetryStartup startup, ConfigRoot config, TimeProvider time) {
        var host        = TelemetryHost.Current();
        var serverUrl   = new StrongBox<string?>(startup.ServerUrl);
        var profileName = new StrongBox<string?>(startup.ProfileName);

        return Start(startup, config, time,
            optOuts => LiveSink(startup, config, time, host, optOuts, () => serverUrl.Value, () => profileName.Value),
            host, serverUrl, profileName);
    }

    /// <summary>The sink a live facade ships through: the run's endpoint, and that endpoint's own spool.</summary>
    /// <param name="optOuts">The saved opt-out count the facade read when it chose to build this sink.</param>
    internal static TelemetryClient LiveSink(
            TelemetryStartup startup, ConfigRoot config, TimeProvider time, TelemetryHost host, int optOuts,
            Func<string?>? serverUrl = null, Func<string?>? profileName = null) {
        var getServerUrl   = serverUrl   ?? (() => startup.ServerUrl);
        var getProfileName = profileName ?? (() => startup.ProfileName);
        return new(FailFastConnect.Handler(), TelemetrySpool.For(config, startup.Endpoint), Token, startup.Endpoint, time, optOuts,
            consent: startup.Source == TelemetryStartup.DesktopSource ? SinkConsent(config, host, optOuts) : null,
            relay: () => TelemetryRelay.Resolve(config, getProfileName(), getServerUrl(), startup.Source, time),
            relayState: TelemetryRelayState.For(config));
    }

    /// <summary>The consent a desktop sink asks before it sends or spools. A saved opt-out withdraws it. One saved after
    /// the sink was built, even with an opt-in after it, leaves the sink nothing to send or spool, but the spool to the
    /// sinks built since: the opt-in cleared it, so what is there now is theirs.</summary>
    internal static Func<bool?> SinkConsent(ConfigRoot config, TelemetryHost host, int optOuts) =>
        () => SavedConsent(config, host) switch {
            null                => null,
            { Enabled: false }  => false,
            { } state           => state.OptOuts == optOuts ? true : null,
        };

    /// The saved choice and opt-out count, or null when the file cannot be read: it may hold an opt-out, so nothing is
    /// sent on it, but a read that fails for a moment is not an opt-out either.
    static (bool Enabled, int OptOuts)? SavedConsent(ConfigRoot config, TelemetryHost host) =>
        TelemetryState.TryRead(config) is { OptOuts: { } optOuts } state ? (TelemetrySettings.Resolve(config, state.Enabled, host).Enabled, optOuts) : null;

    /// <param name="sink">
    /// Invoked only when the facade comes up live, so a run that is opted out builds no HTTP
    /// handler and touches no spool. Internal because the endpoint a run ships to is this class's
    /// to decide, not a caller's; the test assemblies reach it through their grant.
    /// </param>
    /// <param name="host">Defaults to a released build outside CI, which is what a test standing in for a user's run means.</param>
    internal static CliTelemetry Start(
            TelemetryStartup startup, ConfigRoot config, TimeProvider time, Func<ITelemetrySink> sink,
            TelemetryHost host = default) =>
        Start(startup, config, time, _ => sink(), host);

    /// <param name="sink">Given the saved opt-out count the facade read, so the sink and the facade hold the same one.</param>
    internal static CliTelemetry Start(
            TelemetryStartup startup, ConfigRoot config, TimeProvider time, Func<int, ITelemetrySink> sink,
            TelemetryHost host = default, StrongBox<string?>? serverUrl = null, StrongBox<string?>? profileName = null) {
        try {
            // An app-spawned child: no notice, no device id, no events.
            if (startup.Suppressed) return Disabled(time, startup.Unsaved, host);

            // Read once: the opt-out count the sink is built under must be the one this decision saw.
            var saved    = TelemetryState.TryRead(config);
            var decision = TelemetrySettings.Resolve(config, saved is { } state ? state.Enabled : false, host, startup.Unsaved);
            var waiting  = decision.Reason == TelemetrySettings.NotChosenReason;
            var desktop  = startup.Source == TelemetryStartup.DesktopSource;
            // The app outlives the opt-out it starts under, so an opt-in saved later resumes it; it holds no sink until then.
            // A file it cannot read may hold an opt-out, and its count is unknown, so that pauses it too.
            var paused   = desktop && (decision.Enabled ? saved is null : decision.Reason == TelemetrySettings.ConfigReason);
            var enabled  = (decision.Enabled || waiting || paused) && CommandEvents.IsReportable(startup.Command);
            if (!enabled) return Disabled(time, startup.Unsaved, host);

            var version = TelemetryEnvironment.AppVersion(Version());
            // Unreadable: a count no saved file holds, so this run's spool lines match none spooled under a known one.
            var optOuts = saved?.OptOuts ?? -1;

            var telemetry = new CliTelemetry(
                paused ? new NullTelemetrySink() : sink(optOuts),
                startup.Command,
                enabled: !paused,
                waiting || paused ? null : MintDeviceId(config),
                PostHogPayload.OrgGroup(startup.ServerUrl),
                startup.Debug,
                startup.SignupUrl,
                new JsonObject {
                    ["source"]        = startup.Source,
                    ["app_version"]   = version,
                    ["build_channel"] = TelemetryEnvironment.BuildChannel(version),
                    ["os"]            = OS(),
                    ["os_major"]      = Environment.OSVersion.Version.Major,
                    ["arch"]          = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                    ["edition"]       = startup.Edition.Wire(),
                    ["is_ci"]         = TelemetryEnvironment.IsCi(),
                    ["is_headless"]   = HeadlessEnvironment.IsHeadless(),
                },
                time,
                desktopConfig: desktop ? config : null,
                // Live without waiting: a saved choice, an environment variable or the cloud default decided.
                unsaved: waiting ? UnsavedConsent.Pending : UnsavedConsent.Share,
                root: config,
                host: host,
                endpoint: startup.Endpoint,
                edition: startup.Edition,
                newSink: sink,
                serverUrl: serverUrl,
                profileName: profileName);

            // Minted here rather than in Announce so the key is in the shared bag before ANY event
            // can be captured — first_run included, which is once per device and unrepairable by
            // a later run. Gated to the two interactive auth commands so it never attaches to a
            // recap or an import, which have no auth run to correlate, and minted ahead of any lane
            // the command later chooses so every setup/login lane carries it.
            // Not for the desktop app: one key per process would be reused by every sign-in it runs,
            // and the join's loopback hop serves one return only.
            if (startup.Command is "setup" or "login")
                telemetry.Join.Mint();

            telemetry._resumeOnSavedOptIn = paused;
            telemetry._optOuts            = optOuts;
            return telemetry;
        } catch {
            return Disabled(time, host: host);
        }
    }

    /// <summary>Queue an event for the exit flush.</summary>
    public void Capture(ITelemetryEvent e) {
        try {
            Capture(e.Name, e.Properties());
        } catch { /* ignored */ }
    }

    /// <summary>Queue an event stamped at <paramref name="at"/> rather than now, for one that reports a period already over.</summary>
    public void Capture(ITelemetryEvent e, DateTimeOffset at) {
        try {
            Capture(e.Name, e.Properties(), at);
        } catch { /* ignored */ }
    }

    /// <summary>Queue an event that reports a period already over, under the org and edition it was recorded under
    /// rather than this run's.</summary>
    public void Capture(ITelemetryEvent e, DateTimeOffset at, string? org, TelemetryEdition edition) {
        try {
            var properties = e.Properties();
            properties["edition"] = edition.Wire();
            Capture(e.Name, properties, at, org, ownOrg: false);
        } catch { /* ignored */ }
    }

    /// <summary>Queue an event and flush it now; see <see cref="CaptureNow(string, JsonObject)"/>.</summary>
    public void CaptureNow(ITelemetryEvent e) {
        try {
            CaptureNow(e.Name, e.Properties());
        } catch { /* ignored */ }
    }

    void Capture(string name, JsonObject properties, DateTimeOffset? at = null, string? org = null, bool ownOrg = true) {
        try {
            if (!StillEnabled(out var optOuts)) return;

            Enqueue(Stamp(name, properties, at, org, ownOrg), optOuts);
        } catch { /* ignored */ }
    }

    void Enqueue(TelemetryEvent e, int optOuts) {
        lock (_sinkGate) {
            // An opt-out seen by another thread since the check makes this capture one from before it.
            if (Enabled && _optOuts == optOuts) _sink.Enqueue(e);
        }
    }

    TelemetryEvent Stamp(string name, JsonObject properties, DateTimeOffset? at = null, string? org = null, bool ownOrg = true) {
        lock (_sharedGate) {
            foreach (var (key, value) in _shared)
                properties[key] ??= value?.DeepClone();
            if (ownOrg) org = _orgGroup;
        }

        // Stamped here rather than at flush, so a spooled event keeps the org it was captured under.
        if (org is not null) properties["org"] = org;

        var e = new TelemetryEvent(name, properties, at ?? _time.GetUtcNow());

        if (_debug) Console.Error.WriteLine($"[telemetry] {name} {DebugRender(properties)}");

        return e;
    }

    /// <summary>
    /// Attach a property to every event this facade captures from here on. Swallowing like
    /// everything else in this class.
    /// </summary>
    public void AddSharedProperty(string name, JsonNode? value) {
        try {
            if (!Enabled && !CanResume) return;

            lock (_sharedGate) _shared[name] = value;
        } catch { /* ignored */ }
    }

    /// <summary>
    /// The server this run talks to changed after start: events captured from here on carry its org, edition and
    /// login state, while those already captured keep theirs. The endpoint and spool are not re-targeted.
    /// </summary>
    public void Retarget(string? serverUrl, TelemetryEdition edition, bool loggedIn, string? profileName = null) {
        try {
            if (!Enabled && !CanResume) return;

            lock (_sharedGate) {
                _serverUrl.Value     = serverUrl;
                if (profileName is not null) _profileName.Value = profileName;
                _orgGroup            = PostHogPayload.OrgGroup(serverUrl);
                _edition             = edition;
                _shared["edition"]   = edition.Wire();
                _shared["logged_in"] = loggedIn;
            }
        } catch { /* ignored */ }
    }

    /// <summary>
    /// Attach several properties as ONE step, so no event can be captured carrying half of them.
    /// The returned web identity arrives as a set — an arm and one id per host — and an event
    /// holding one host's id while the other is still missing would read as a real absence rather
    /// than a moment mid-merge.
    /// </summary>
    public void AddSharedProperties(JsonObject properties) {
        try {
            if (!Enabled && !CanResume) return;

            lock (_sharedGate) {
                foreach (var (name, value) in properties)
                    _shared[name] = value?.DeepClone();
            }
        } catch { /* ignored */ }
    }

    /// <summary>
    /// Queue an event and flush immediately, rather than leaving it for the exit-time flush.
    /// Deliberately sync-over-async: setup funnel steps must reach PostHog before an abandoned
    /// run dies — the population being measured is people who quit mid-setup and never run kcap
    /// again, so a deferred event is a lost event, not a delayed one. Safe here because this is a
    /// console app with no SynchronizationContext to deadlock against; do not convert to
    /// fire-and-forget. The desktop app is the exception: its callers sit on the UI thread, where
    /// the wait could deadlock and a file read stalls, so only the stamping is done there; the consent check,
    /// the queueing and the flush run in order on a background task, which <see cref="FlushAndClose"/> awaits.
    /// </summary>
    void CaptureNow(string name, JsonObject properties) {
        if (!_desktop) {
            Capture(name, properties);
            FlushAndClose().GetAwaiter().GetResult();
            return;
        }

        if (!Enabled && !CanResume) return;

        // Read before stamping, in memory only: the count lets an opt-out landing before the background step drop the
        // event; one captured while paused is dropped here, since an opt-in saved since cannot say when it was captured.
        var optOuts = _optOuts;
        var live    = Enabled;
        var e       = live ? Stamp(name, properties) : null;
        lock (_eagerGate) {
            _pendingEager = _pendingEager.ContinueWith(
                previous => {
                    try {
                        // Also resumes a paused app on a saved opt-in.
                        if (StillEnabled() && e is not null) Enqueue(e, optOuts);
                    } catch { /* ignored */ }
                    return FlushNow();
                },
                TaskScheduler.Default
            ).Unwrap();
        }
    }

    public void RecordCommand(string command, string[] args, int exitCode, long durationMs) {
        try {
            if (!Enabled || !CommandEvents.IsReportable(command)) return;

            Capture(new CliCommandRanEvent(
                CommandEvents.ReportableCommand(command), CommandEvents.Subcommand(command, args),
                CliCommandRanEvent.ResultOf(exitCode), exitCode,
                DurationBuckets.From(TimeSpan.FromMilliseconds(durationMs))));
        } catch { /* ignored */ }
    }

    /// <summary>Ship what is queued, after any eager capture still in flight, within the flush budget.</summary>
    public async Task FlushAndClose() {
        try {
            Task pending;
            lock (_eagerGate) pending = _pendingEager;
            await pending.WaitAsync(FlushBudget, _time);
        } catch { /* ignored */ }

        await FlushNow();
    }

    async Task FlushNow() {
        try {
            if (!StillEnabled() || StillWaiting() || DeviceId() is not { } deviceId) return;

            await _sink.FlushAsync(deviceId, FlushBudget);
        } catch { /* ignored */ }
    }

    /// <summary>The id to send under, minted on the first flush after a wait ends.</summary>
    string? DeviceId() {
        if (_deviceId is { } id) return id;
        if (_root is not { } root) return null;

        lock (_deviceIdGate) {
            if (_deviceId is null) {
                var minted = MintDeviceId(root);
                _deviceIdSaved = _config is not null && TelemetryDeviceId.ReadPersisted(_config) == minted;
                _deviceId      = minted;
            }
            return _deviceId;
        }
    }

    // An id that cannot be saved still gets an in-memory one rather than turning telemetry off: going dark
    // on a disk hiccup costs more than a slightly inflated unique-device count.
    static string MintDeviceId(ConfigRoot config) =>
        TelemetryDeviceId.GetOrCreate(config) ?? Guid.NewGuid().ToString("N");

    /// <summary>
    /// The run settled its edition. The cloud edition ends the wait: the notice is due, and what was held goes with
    /// the next flush. The local edition goes back to waiting, unless a choice was saved or made in this run.
    /// </summary>
    public void SettleEdition(bool local) {
        try {
            if (!Enabled) return;

            if (local) {
                if (_choiceOpen) _unsaved = UnsavedConsent.Pending;
                return;
            }

            if (_unsaved != UnsavedConsent.Pending) return;

            _unsaved = UnsavedConsent.Share;
            if (_root is { } root) Announce(root);
        } catch { /* ignored */ }
    }

    /// <summary>The caller saved an opt-in: the wait ends, and what was held goes with the next flush.</summary>
    public void OptedIn(ConfigRoot config) {
        try {
            _choiceOpen = false;
            if (!Enabled || _unsaved != UnsavedConsent.Pending) return;

            _unsaved = UnsavedConsent.Share;
            Announce(config);
        } catch { /* ignored */ }
    }

    /// <summary>
    /// The user switches usage data on: saves the opt-in and, in the desktop app paused by an opt-out, resumes under
    /// the same device id with the report of the switch queued first and sent at once. Captures wait while it runs, so
    /// none can resume the app first or go ahead of the report.
    /// </summary>
    /// <returns>Whether the opt-in was saved.</returns>
    public bool OptIn(ConfigRoot config, UsageDataVia via) {
        var saved    = false;
        var reported = false;
        try {
            lock (_sinkGate) {
                saved = TelemetryState.Switch(true, config, out var was);
                // A live app may not have noticed an opt-out saved elsewhere yet; ending it is a switch all the same.
                var switched = saved && (Resume() || (was == false && Enabled && Restart(out _)));
                if (switched && _unsaved != UnsavedConsent.Pending && !EnvironmentDecides()) {
                    _sink.Enqueue(Stamp(UsageDataSwitchedEvent.Spec.Name, new UsageDataSwitchedEvent(UsageDataState.On, via).Properties()));
                    reported = true;
                }
            }
            if (saved) OptedIn(config);
            if (reported) _ = Task.Run(FlushAndClose);
        } catch { /* ignored */ }

        return saved;
    }

    /// <summary>The CLI saved an opt-in that ended a saved opt-out: reported with the exit flush.</summary>
    public void SwitchedOn(UsageDataVia via) {
        try {
            if (!Enabled || _unsaved == UnsavedConsent.Pending || EnvironmentDecides()) return;

            Capture(new UsageDataSwitchedEvent(UsageDataState.On, via));
        } catch { /* ignored */ }
    }

    /// <summary>
    /// The user switches usage data off: stops this process as <see cref="DiscardAndDisable"/> does, saves the opt-out,
    /// then reports the switch on its own, so nothing captured before it goes with it. The desktop app sends the report
    /// off the calling thread; the CLI waits for it, up to the flush budget.
    /// </summary>
    /// <returns>Whether the opt-out was saved; an unsaved one reports nothing.</returns>
    public bool SwitchOff(ConfigRoot config, UsageDataVia via) {
        TelemetryEvent? report = null;
        string?         id     = null;
        try {
            if (StillEnabled() && _unsaved != UnsavedConsent.Pending && !EnvironmentDecides()
             && TelemetryState.TryRead(config) is { Enabled: not false } && DeviceId() is { } deviceId) {
                report = Stamp(UsageDataSwitchedEvent.Spec.Name, new UsageDataSwitchedEvent(UsageDataState.Off, via).Properties());
                id     = deviceId;
            }
        } catch { /* ignored */ }

        var sink = _sink;
        DiscardAndDisable();
        var saved = TelemetryState.SetEnabled(false, config);
        _resumeOnSavedOptIn = saved;
        if (saved) EndWait();

        try {
            if (saved && report is not null && id is not null) {
                var sent = Task.Run(() => sink.SendAlone(report, id, FlushBudget));
                if (!_desktop) sent.GetAwaiter().GetResult();
            }
        } catch { /* ignored */ }

        return saved;
    }

    /// A managed setting, an environment variable or the build outranks a saved choice, so saving one switches nothing.
    bool EnvironmentDecides() =>
        (_config is { } config ? TelemetrySettings.Resolve(config, false, Host) : TelemetrySettings.Resolve(false, Host)).Reason
            != TelemetrySettings.ConfigReason;

    bool CanResume => _newSink is not null;

    bool Resume() {
        if (Enabled || _config is null || _newSink is null) return false;

        lock (_sinkGate) {
            // The build and environment still decide: only a saved opt-in they allow resumes.
            if (Enabled || SavedConsent(_config, Host) is not { Enabled: true } saved) return false;

            // Built first, so a factory that throws leaves the facade as it was.
            var next            = _newSink(saved.OptOuts);
            _optOuts            = saved.OptOuts;
            _sink               = next;
            _resumeOnSavedOptIn = false;
            Enabled             = true;
            return true;
        }
    }

    /// <summary>A choice saved since the wait began, by this process or another, ends it.</summary>
    bool StillWaiting() {
        if (_unsaved != UnsavedConsent.Pending) return false;

        var seen   = _sink;
        var choice = _root is null ? null : TelemetryState.TryRead(_root);
        AfterChoiceRead?.Invoke();
        switch (choice) {
            case { Enabled: true } state when state.OptOuts == _optOuts:
                _choiceOpen = false;
                _unsaved    = UnsavedConsent.Share;
                return false;
            // Opted out and back in: what was held goes, and what others spooled since the opt-in stays.
            case { Enabled: true }:
                StopOnSavedOptOut(seen, keepSpool: true);
                return true;
            case { Enabled: false }:
                StopOnSavedOptOut(seen);
                return true;
            default:
                return true;
        }
    }

    bool StillEnabled() => StillEnabled(out _);

    /// <param name="optOuts">The saved opt-out count the facade was found live under.</param>
    bool StillEnabled(out int optOuts) {
        optOuts = _optOuts;
        if (!Enabled && _resumeOnSavedOptIn) Resume();
        if (!Enabled) return false;
        if (_config is null) {
            optOuts = _optOuts;
            return true;
        }

        var seen   = _sink;
        var choice = SavedConsent(_config, Host);
        AfterChoiceRead?.Invoke();
        switch (choice) {
            case null:
                return false;
            case { Enabled: false }:
                StopOnSavedOptOut(seen);
                return false;
            case { } consent when consent.OptOuts != _optOuts:
                if (!Restart(out optOuts)) return false;
                break;
            case { } consent:
                optOuts = consent.OptOuts;
                break;
        }
        if (!_deviceIdSaved) return true;
        // A device id deleted while the app runs makes a new device; sending on under the old one would link the two.
        // One that cannot be read just now sends nothing, as an unreadable choice does.
        if (!TelemetryDeviceId.TryReadPersisted(_config, out var saved)) return false;
        if (saved == _deviceId) return true;
        // The spool is shared, and what other processes put there now is theirs, under the new id.
        try {
            lock (_sinkGate) {
                if (!ReferenceEquals(_sink, seen)) return false;
                _sink.Abandon();
                _resumeOnSavedOptIn = false;
                Enabled             = false;
            }
        } catch { /* ignored */ }
        return false;
    }

    /// <summary>Opted out and back in since the sink was built: drops what this process holds, keeps the spool, which
    /// the opt-in cleared and other processes have filled since, and sends on through a fresh sink under the same device id.</summary>
    bool Restart(out int optOuts) {
        lock (_sinkGate) {
            optOuts = _optOuts;
            if (!Enabled || _config is null || _newSink is null) return false;
            if (SavedConsent(_config, Host) is not { Enabled: true } saved) return false;
            // Another thread may have restarted it already.
            if (saved.OptOuts == _optOuts) return true;

            // Built first, so a factory that throws leaves the facade as it was.
            var next = _newSink(saved.OptOuts);
            _choiceOpen = false;
            EndWait();
            _sink.Abandon();
            _optOuts = optOuts = saved.OptOuts;
            _sink    = next;
            return true;
        }
    }

    /// <param name="seen">The sink current when the opt-out was read: one swapped since was built under a newer choice,
    /// such as an opt-in saved in between, and is left running.</param>
    void StopOnSavedOptOut(ITelemetrySink seen, bool keepSpool = false) {
        lock (_sinkGate) {
            if (!ReferenceEquals(_sink, seen)) return;
            EndWait();
            Stop(resumeOnSavedOptIn: true, keepSpool);
        }
    }

    /// A saved opt-out ends a wait on the choice, so an opt-in after it is a switch back on.
    void EndWait() {
        if (_unsaved == UnsavedConsent.Pending) _unsaved = UnsavedConsent.Share;
    }

    /// <summary>
    /// Stops this process sending and drops what it queued. The saved opt-out alone would not stop it: the facade
    /// resolved live before the command that saves it ran, and may already hold <c>first_run</c>.
    /// </summary>
    public void DiscardAndDisable() => Stop(resumeOnSavedOptIn: false);

    /// <param name="resumeOnSavedOptIn">Whether the stop is a saved opt-out, which a saved opt-in from any process ends.</param>
    /// <param name="keepSpool">Whether the spool holds only what other processes put there since an opt-in.</param>
    void Stop(bool resumeOnSavedOptIn, bool keepSpool = false) {
        try {
            _choiceOpen = false;
            lock (_sinkGate) {
                if (keepSpool) _sink.Abandon();
                else _sink.Discard();
                _resumeOnSavedOptIn = resumeOnSavedOptIn;
                Enabled             = false;
            }
        } catch { /* ignored */ }
    }

    /// <summary>
    /// Shows the one-time privacy notice and queues <c>first_run</c>. Called once the shared bag
    /// is complete, because <c>first_run</c> is captured here and is once per device — a
    /// property missing from it is missing for good.
    ///
    /// <para>"mcp-server" is the pseudo-command long-lived MCP servers start under, on top of the
    /// denylisted "mcp" (see <see cref="McpTelemetry"/>) — an agent-spawned, non-interactive process
    /// whose stderr no human is watching. kcap-memory/-sessions/-flows/-review auto-register and
    /// spawn on every agent session, so on a fresh machine one of them is plausibly the very first
    /// kcap-family process ever run. Letting the notice fire there would print the disclosure into a
    /// void AND consume the once-per-device marker, so no human-invoked command would ever show it —
    /// silently reproducing the silent-by-default posture this feature exists to avoid. Refused here
    /// rather than at the call site, so a new server cannot consume it by forgetting.</para>
    /// </summary>
    public void Announce(ConfigRoot config) {
        try {
            // The desktop app's stderr reaches no one; it shows the notice on screen instead.
            if (!Enabled || _command == "mcp-server" || _desktop || _unsaved == UnsavedConsent.Pending) return;
            if (TelemetryState.TryRead(config) is not { NoticeShown: false }) return;

            Console.Error.WriteLine(
                "kcap collects pseudonymous usage data — command names, never flag names, argument values,");
            Console.Error.WriteLine(
                "file paths, or transcript content. It can be associated with your workspace and its creator.");
            Console.Error.WriteLine(TelemetryConfigured.From(config).Managed is not null
                ? "Your organization manages this setting; ask your administrator to change it."
                : "Opt out: kcap config set telemetry off (or DO_NOT_TRACK=1).");
            Console.Error.WriteLine("https://capacitor.kurrent.io/privacy");

            // Once per device only if the marker that says so was saved; otherwise the next run shows it again.
            if (TelemetryState.MarkNoticeShown(config)) Capture(new FirstRunEvent());
        } catch { /* ignored */ }
    }

    /// <summary>Whether the desktop app still owes this device the one-time disclosure.</summary>
    public bool NoticeDue(ConfigRoot config) {
        try {
            return Enabled && _unsaved != UnsavedConsent.Pending && TelemetryState.TryRead(config) is { NoticeShown: false };
        } catch {
            return false;
        }
    }

    /// <summary>The desktop app showed the disclosure: marks it shown for every kcap process on this device
    /// and queues <c>first_run</c>, as <see cref="Announce"/> does for the console.</summary>
    public void AcknowledgeNotice(ConfigRoot config) {
        try {
            if (!NoticeDue(config)) return;

            // Sent now: the marker is already saved, so an app killed before its next flush would
            // otherwise lose the once-per-device event for good. An unsaved marker shows the notice again.
            if (TelemetryState.MarkNoticeShown(config)) CaptureNow(new FirstRunEvent());
        } catch { /* ignored */ }
    }

    /// <summary>
    /// Debug render with the join key redacted. <see cref="Capture(string, JsonObject, DateTimeOffset?, string?, bool)"/> prints the whole merged
    /// properties object, so without this a <c>KCAP_TELEMETRY_DEBUG=1</c> run would emit the
    /// bridge key to stderr on every event — and an access log holding that key is a
    /// copy of the join.
    /// <para>A placeholder rather than omission: the useful debug signal is WHETHER the property
    /// is attached, which the placeholder shows. The value itself is only ever needed in PostHog,
    /// where it legitimately lives.</para>
    /// </summary>
    static string DebugRender(JsonObject properties) {
        if (properties[SetupJoin.PropertyName] is null) return properties.ToJsonString();

        var redacted = properties.DeepClone().AsObject();
        redacted[SetupJoin.PropertyName] = "[set]";

        return redacted.ToJsonString();
    }

    static string Version() =>
        typeof(CliTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "";

    static string OS() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)   ? "macos"
        : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
        : "other";
}
