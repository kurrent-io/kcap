using System.Runtime.Versioning;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// <see cref="AgentOrchestrator.RefreshAdvertisedCapabilities"/>: the one path through which a
/// running daemon re-advertises its vendor CLI versions, shared by the binary watcher and the
/// certification rejection. Re-probes the real stub binary rather than faking the probe, so what is
/// pinned is the advertisement the server would see.
/// </summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorCapabilityRefreshTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string MissingCli = "/definitely/missing/claude";

    string StubClaude(string version) =>
        Tmp.CreateExecutable("claude", $"#!/bin/sh\necho '{version} (Claude Code)'\n");

    static UnattendedVendorCapability Advertised(string? version) =>
        new("claude", version, DaemonRunner.ClaudeLauncherPolicyVersion, false);

    static (AgentOrchestrator Orchestrator, CaptureServerConnection Server, DaemonConfig Config) Build(
            string cliPath, IReadOnlyList<UnattendedVendorCapability>? advertised) {
        var server   = new CaptureServerConnection();
        var launcher = new SpyHostedAgentLauncher("claude", cliPath) { SupportsUnattended = true };
        DaemonConfig? captured = null;
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(),
            new Dictionary<string, IHostedAgentLauncher> { ["claude"] = launcher },
            configure: config => {
                config.UnattendedVendors             = ["claude"];
                config.UnattendedVendorCapabilities  = advertised;
                captured = config;
            });
        return (orch, server, captured!);
    }

    static (AgentOrchestrator Orchestrator, CaptureServerConnection Server, DaemonConfig Config) BuildWithCatalog(
            StubCatalogFactory factory, Dictionary<string, VendorModelOption[]>? initial,
            bool supported = true, Exception? registerThrow = null,
            Func<DaemonCapabilitiesUpdate, DaemonCapabilitiesUpdateResponse?>? capabilityUpdate = null,
            bool classifyAtStartup = false) {
        // A server that takes updates builds them from the orchestrator's config, as the one DI singleton does.
        var shared = capabilityUpdate is null
            ? null
            : new DaemonConfig { Name = "test", ServerUrl = "http://127.0.0.1:1", Binaries = TestBinaries.None };
        var server = new CaptureServerConnection(shared) { RegisterDaemonThrow = registerThrow, CapabilityUpdate = capabilityUpdate };
        DaemonConfig? captured = null;
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            extraRuntimeFactories: [factory], sharedConfig: shared,
            configure: config => {
                config.UnattendedVendors            = [];
                config.UnattendedVendorCapabilities = [];
                config.VendorModels                 = initial;
                config.SupportedVendors             = supported ? [factory.Vendor] : [];
                if (classifyAtStartup) {
                    var statuses = DaemonRunner.ClassifyUnattendedVendors([factory]);
                    config.UnattendedVendors = DaemonRunner.AdvertisedUnattendedVendors(statuses);
                    config.StartupUnattendedClassificationPending = statuses.Any(s => s.ProbeFailed);
                }
                captured = config;
            });
        return (orch, server, captured!);
    }

    static Dictionary<string, VendorModelOption[]> Catalog(params VendorModelOption[] pi) =>
        new(StringComparer.Ordinal) { ["pi"] = pi };

    static string? ClaudeVersion(DaemonConfig config) =>
        config.UnattendedVendorCapabilities!.Single(c => c.Vendor == "claude").CliVersion;

    [Test]
    public async Task Discovery_refresh_advertises_a_vendor_installed_after_startup() {
        var factory = new StubCatalogFactory("cursor", models: null);
        var (orch, server, config) = BuildWithCatalog(factory, initial: null, supported: false);
        await using var _ = orch;

        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;

        await Assert.That(config.SupportedVendors).IsEquivalentTo(["cursor"]);
        await Assert.That(config.AcpPresetVendors).IsEquivalentTo(["cursor"]);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
    }

    /// <summary>A republish asked for with nothing else changed, as a new capacity is, has only the request to go on:
    /// one whose publication failed is sent by the next pass.</summary>
    [Test]
    public async Task A_republish_that_failed_is_sent_by_the_next_refresh() {
        var factory = new StubCatalogFactory("cursor", models: null);
        var (orch, server, _) = BuildWithCatalog(factory, initial: null, supported: true, classifyAtStartup: true);
        await using var __ = orch;

        server.RegisterDaemonThrow = new InvalidOperationException("hub is down");
        orch.RepublishRegistration("capacity");
        await orch.CapabilityRefreshForTest;
        var failed = server.RegisterDaemonCalls;
        await Assert.That(failed).IsGreaterThan(0);

        server.RegisterDaemonThrow = null;
        orch.RefreshExperimentalSettings("unrelated");
        await orch.CapabilityRefreshForTest;

        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(failed + 1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task Discovery_retries_withheld_classification_without_an_installation_change(bool throws, bool startup) {
        var factory = new StubCatalogFactory("cursor", models: null) {
            CliPathOverride = "",
            UnattendedProbe = () => throws
                ? throw new TimeoutException("temporary probe failure")
                : new(false, "cursor_reviewer_version_unresolved: temporary probe failure", ProbeFailed: true)
        };
        var (orch, server, config) = BuildWithCatalog(factory, initial: null, supported: startup, classifyAtStartup: startup);
        await using var _ = orch;
        var discoveryPublications = startup ? 0 : 1;

        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        await Assert.That(config.SupportedVendors).IsEquivalentTo(["cursor"]);
        await Assert.That(config.UnattendedVendors).IsEmpty();
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(discoveryPublications);

        factory.UnattendedProbe = () => new(true, null);
        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        await Assert.That(config.UnattendedVendors).IsEquivalentTo(["cursor"]);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(discoveryPublications + 1);

        var probes = factory.UnattendedProbeCalls;
        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        await Assert.That(factory.UnattendedProbeCalls).IsEqualTo(probes);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(discoveryPublications + 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_permanent_refusal_does_not_schedule_repeated_classifications(bool startup) {
        var factory = new StubCatalogFactory("gemini", models: null) {
            CliPathOverride = "",
            UnattendedProbe = () => new(false, "gemini_unattended_reviewer_disabled")
        };
        var (orch, server, _) = BuildWithCatalog(factory, initial: null, supported: startup, classifyAtStartup: startup);
        await using var _ = orch;
        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        var probes = factory.UnattendedProbeCalls;
        var registrations = server.RegisterDaemonCalls;

        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        await Assert.That(factory.UnattendedProbeCalls).IsEqualTo(probes);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(registrations);
    }

    [Test]
    public async Task Periodic_discovery_runs_without_a_login_shell_PATH_probe() {
        var factory = new StubCatalogFactory("cursor", models: null);
        var (orch, server, _) = BuildWithCatalog(factory, initial: null, supported: false);
        await using var _ = orch;
        var time = new FakeTimeProvider();
        using var refresh = new AgentDiscoveryRefresh(null, orch, time, NullLogger<AgentDiscoveryRefresh>.Instance);
        await refresh.StartAsync(CancellationToken.None);
        try {
            using var deadline = new CancellationTokenSource(BoundedWait.Deadline);
            while (server.RegisterDaemonCalls == 0) {
                time.Advance(TimeSpan.FromMinutes(1));
                await Task.Delay(20, deadline.Token);
            }
            await orch.CapabilityRefreshForTest;
            await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
        } finally {
            await refresh.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task Unchanged_discovery_does_not_probe_catalogs_or_republish() {
        var factory = new StubCatalogFactory("cursor", models: null);
        var (orch, server, _) = BuildWithCatalog(factory, initial: null);
        await using var _ = orch;

        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;

        await Assert.That(factory.ProbeCalls).IsEqualTo(0);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Discovery_retries_a_failed_publication_on_the_next_poll() {
        var factory = new StubCatalogFactory("cursor", models: null);
        var (orch, server, _) = BuildWithCatalog(factory, initial: null, supported: false,
            registerThrow: new IOException("temporary disconnect"));
        await using var _ = orch;

        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);

        server.RegisterDaemonThrow = null;
        orch.RefreshAgentDiscovery();
        await orch.CapabilityRefreshForTest;
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(2);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_changed_binary_is_re_advertised_with_its_installed_version() {
        Skip.Unless(!OperatingSystem.IsWindows(), "The stub binary is a POSIX shell script.");
        var (orch, server, config) = Build(StubClaude("2.1.263"), [Advertised("2.1.259")]);
        await using var _ = orch;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(ClaudeVersion(config)).IsEqualTo("2.1.263");
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task An_unchanged_advertisement_is_not_re_registered() {
        Skip.Unless(!OperatingSystem.IsWindows(), "The stub binary is a POSIX shell script.");
        var (orch, server, _) = Build(StubClaude("2.1.263"), advertised: null);
        await using var __ = orch;

        orch.RefreshAdvertisedCapabilities("first");
        await orch.CapabilityRefreshForTest;
        orch.RefreshAdvertisedCapabilities("second");
        await orch.CapabilityRefreshForTest;

        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
    }

    [Test]
    public async Task A_failed_reprobe_keeps_the_advertised_version() {
        var (orch, _, config) = Build(MissingCli, [Advertised("2.1.259")]);
        await using var __ = orch;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(ClaudeVersion(config)).IsEqualTo("2.1.259");
    }

    // A certification rejection means the server's copy disagrees with the installed binary, so
    // that path republishes even when the local advertisement already reads the same.
    [Test]
    public async Task A_republish_request_re_registers_an_unchanged_advertisement() {
        var (orch, server, _) = Build(MissingCli, advertised: null);
        await using var __ = orch;

        orch.RefreshAdvertisedCapabilities("first");
        await orch.CapabilityRefreshForTest;
        orch.RefreshAdvertisedCapabilities("rejection", republishUnchanged: true);
        await orch.CapabilityRefreshForTest;

        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(2);
    }

    // The refresh is single-flighted, so a rejection's republish request that lands while a
    // watcher-triggered pass is running is folded into that pass or its rerun. Folding must not
    // drop the republish, or the retry the rejection promised meets the same stale server copy.
    [Test]
    public async Task A_republish_request_folded_into_a_running_pass_still_re_registers() {
        var (orch, server, _) = Build(MissingCli, advertised: null);
        await using var __ = orch;

        orch.RefreshAdvertisedCapabilities("first");
        await orch.CapabilityRefreshForTest;

        orch.RefreshAdvertisedCapabilities("watcher");
        orch.RefreshAdvertisedCapabilities("rejection", republishUnchanged: true);
        await orch.CapabilityRefreshForTest;

        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(2);
    }

    /// <summary>A retry for one vendor must not probe another: one still stuck would be turned away and ask
    /// for a retry of its own, and two slow vendors would keep each other probing.</summary>
    [Test]
    public async Task A_vendor_catalog_refresh_probes_that_vendor_alone() {
        var cursor = new StubCatalogFactory("cursor", [new("composer-2.5", "Composer 2.5")], ["/cursor/cli-config.json"]);
        var other  = new StubCatalogFactory("opencode", [new("opencode/big-pickle", "Big Pickle")], ["/opencode/auth.json"]);
        DaemonConfig? captured = null;
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            extraRuntimeFactories: [cursor, other],
            configure: config => {
                config.UnattendedVendors            = [];
                config.UnattendedVendorCapabilities = [];
                config.VendorModels                 = new(StringComparer.Ordinal);
                config.SupportedVendors             = ["cursor", "opencode"];
                captured = config;
            });
        await using var _ = orch;

        orch.RefreshVendorCatalog("cursor", "test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(cursor.ProbeCalls).IsEqualTo(1);
        await Assert.That(other.ProbeCalls).IsEqualTo(0);
        await Assert.That(captured!.VendorModels!["cursor"].Single().Value).IsEqualTo("composer-2.5");
        await Assert.That(captured.VendorModels.ContainsKey("opencode")).IsFalse();
    }

    [Test]
    public async Task A_changed_catalog_is_republished_by_reference_swap_and_pulses_status() {
        var (orch, server, config) = BuildWithCatalog(new StubCatalogFactory("pi", [new("p/a", "A · p")]), Catalog());
        await using var _ = orch;
        var before = config.VendorModels;
        var v0     = orch.StatusNotifierForTest.Version;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(ReferenceEquals(config.VendorModels, before)).IsFalse();
        await Assert.That(config.VendorModels!["pi"].Single().Value).IsEqualTo("p/a");
        await Assert.That(before!["pi"]).IsEmpty();
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
        await Assert.That(orch.StatusNotifierForTest.Version).IsGreaterThan(v0);
    }

    /// <summary>A server that takes capability updates gets the change on its own, so no agent is re-registered and
    /// no terminal mirror resyncs.</summary>
    [Test]
    public async Task A_changed_catalog_reaches_a_server_that_takes_updates_without_a_re_registration() {
        var (orch, server, _) = BuildWithCatalog(new StubCatalogFactory("pi", [new("p/a", "A · p")]), Catalog(),
            capabilityUpdate: _ => new(true));
        await using var __ = orch;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(server.CapabilityUpdates.Single().VendorModels!["pi"].Single().Value).IsEqualTo("p/a");
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_capacity_change_reaches_a_server_that_takes_updates_without_a_re_registration() {
        var (orch, server, config) = BuildWithCatalog(new StubCatalogFactory("pi", models: null), initial: null,
            capabilityUpdate: _ => new(true));
        await using var __ = orch;

        config.MaxConcurrentAgents = 7;
        orch.RepublishRegistration("settings");
        await orch.CapabilityRefreshForTest;

        await Assert.That(server.CapabilityUpdates.Single().MaxAgents).IsEqualTo(7);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
    }

    [Test]
    public async Task An_equal_content_reprobe_neither_republishes_nor_swaps() {
        var (orch, server, config) = BuildWithCatalog(new StubCatalogFactory("pi", [new("p/a", "A · p")]), Catalog(new VendorModelOption("p/a", "A · p")));
        await using var _ = orch;
        var before = config.VendorModels;
        var v0     = orch.StatusNotifierForTest.Version;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(ReferenceEquals(config.VendorModels, before)).IsTrue();
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
        await Assert.That(orch.StatusNotifierForTest.Version).IsEqualTo(v0);
    }

    [Test]
    public async Task A_null_reprobe_keeps_the_previous_entry() {
        var stub = new StubCatalogFactory("pi", null);
        var (orch, server, config) = BuildWithCatalog(stub, Catalog(new VendorModelOption("p/a", "A · p")));
        await using var _ = orch;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(stub.ProbeCalls).IsEqualTo(1);
        await Assert.That(config.VendorModels!["pi"].Single().Value).IsEqualTo("p/a");
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_republish_only_request_spawns_no_catalog_probe() {
        var stub = new StubCatalogFactory("pi", [new("p/b", "B · p")]);
        var (orch, server, config) = BuildWithCatalog(stub, Catalog(new VendorModelOption("p/a", "A · p")));
        await using var _ = orch;

        orch.RepublishRegistration("capacity changed");
        await orch.CapabilityRefreshForTest;

        await Assert.That(stub.ProbeCalls).IsEqualTo(0);
        await Assert.That(config.VendorModels!["pi"].Single().Value).IsEqualTo("p/a");
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
    }

    [Test]
    public async Task MXC_only_refresh_pulses_local_status_without_republishing_the_transport() {
        var (orch, server, config) = BuildWithCatalog(new StubCatalogFactory("pi", models: null), initial: null, supported: false);
        await using var lifetime = orch;
        config.CodexPath = "/definitely/missing/codex";
        var store = new ExperimentalSettingsStore(config.ConfigRoot);
        var profile = config.Profiles.Name;
        var before = orch.StatusNotifierForTest.Version;
        var generation = config.CodexResolution.Generation;
        await store.SetAsync(profile, ExperimentalFeatures.CodexMxc.Id, true, CancellationToken.None);
        orch.RefreshExperimentalSettings("MXC enabled");
        await orch.CapabilityRefreshForTest;

        await Assert.That(config.CodexResolution.MxcEnabled).IsEqualTo(OperatingSystem.IsWindows());
        await Assert.That(config.CodexResolution.Generation).IsEqualTo(generation);
        await Assert.That(orch.StatusNotifierForTest.Version > before).IsEqualTo(OperatingSystem.IsWindows());
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
        await Assert.That(server.CapabilityUpdates.Count).IsEqualTo(0);

        var saved = File.ReadAllText(store.Path);
        File.WriteAllText(store.Path, "{");
        orch.RefreshExperimentalSettings("unreadable file");
        await orch.CapabilityRefreshForTest;
        await Assert.That(config.CodexResolution.MxcEnabled).IsEqualTo(OperatingSystem.IsWindows());
        await Assert.That(config.CodexResolution.Generation).IsEqualTo(generation);
        File.WriteAllText(store.Path, saved);

        await store.SetAsync(profile, ExperimentalFeatures.CodexMxc.Id, false, CancellationToken.None);
        await store.SetAsync(profile, ExperimentalFeatures.CodexAppServer.Id, true, CancellationToken.None);
        orch.RefreshExperimentalSettings("transport and MXC changed");
        await orch.CapabilityRefreshForTest;
        await Assert.That(config.CodexResolution.MxcEnabled).IsFalse();
        await Assert.That(config.CodexResolution.SwitchOn).IsTrue();
        await Assert.That(config.CodexResolution.Generation).IsEqualTo(generation + 1);
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
    }

    /// <summary>A switch flip says nothing about any vendor's models, so the refresh it triggers re-resolves
    /// Codex without spawning a catalog probe.</summary>
    [Test]
    public async Task An_experimental_settings_change_spawns_no_catalog_probe() {
        var stub = new StubCatalogFactory("pi", [new("p/b", "B · p")]);
        var (orch, _, config) = BuildWithCatalog(stub, Catalog(new VendorModelOption("p/a", "A · p")));
        await using var _ = orch;
        config.CodexPath = "/definitely/missing/codex";
        using var watcher = new ExperimentalSettingsWatcher(
            config, orch, NullLogger<ExperimentalSettingsWatcher>.Instance, TimeProvider.System);
        await watcher.StartAsync(CancellationToken.None);
        await watcher.Watching.WaitAsync(TimeSpan.FromSeconds(30));

        await new ExperimentalSettingsStore(config.ConfigRoot)
            .SetAsync(config.Profiles.Name, ExperimentalFeatures.CodexAppServer.Id, true, CancellationToken.None);
        // As long as the start above: on a loaded host the event and the refresh wait for the pool alike.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!config.CodexResolution.SwitchOn && DateTime.UtcNow < deadline) await Task.Delay(20);
        await orch.CapabilityRefreshForTest;
        await watcher.StopAsync(CancellationToken.None);

        await Assert.That(config.CodexResolution.SwitchOn).IsTrue();
        await Assert.That(stub.ProbeCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_vendor_the_daemon_does_not_advertise_is_never_probed() {
        var stub = new StubCatalogFactory("pi", [new("p/a", "A · p")], paths: ["/nonexistent/auth.json"]);
        var (orch, server, config) = BuildWithCatalog(stub, initial: null, supported: false);
        await using var _ = orch;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(stub.ProbeCalls).IsEqualTo(0);
        await Assert.That(config.VendorModels).IsNull();
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_failed_re_register_still_pulses_local_status_for_a_changed_catalog() {
        var (orch, _, config) = BuildWithCatalog(new StubCatalogFactory("pi", [new("p/a", "A · p")]), Catalog(),
            registerThrow: new InvalidOperationException("hub down"));
        await using var _ = orch;
        var v0 = orch.StatusNotifierForTest.Version;

        orch.RefreshAdvertisedCapabilities("test");
        try { await orch.CapabilityRefreshForTest; } catch (InvalidOperationException) { }

        await Assert.That(config.VendorModels!["pi"].Single().Value).IsEqualTo("p/a");
        await Assert.That(orch.StatusNotifierForTest.Version).IsGreaterThan(v0);
    }

    [Test]
    public async Task A_catalog_producer_with_fingerprint_paths_is_probed_before_it_has_an_entry() {
        var stub = new StubCatalogFactory("pi", [new("p/a", "A · p")], paths: ["/nonexistent/auth.json"]);
        var (orch, server, config) = BuildWithCatalog(stub, initial: null);
        await using var _ = orch;

        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;

        await Assert.That(config.VendorModels!["pi"].Single().Value).IsEqualTo("p/a");
        await Assert.That(server.RegisterDaemonCalls).IsEqualTo(1);
    }

    /// A reader takes the reference once, as the status IPC does; a refresh publishing meanwhile
    /// must never hand it a dictionary that changes under enumeration.
    [Test]
    public async Task A_status_serializer_racing_a_refresh_sees_a_whole_dictionary() {
        var models = Enumerable.Range(0, 2000).Select(i => new VendorModelOption($"p/{i}", $"{i} · p")).ToArray();
        var (orch, _, config) = BuildWithCatalog(new StubCatalogFactory("pi", models), Catalog());
        await using var _ = orch;

        var serializing = Task.Run(() => {
            for (var i = 0; i < 200; i++) {
                var snapshot = config.VendorModels;
                var json     = JsonSerializer.Serialize(new DaemonInfoDto("d", "1", "s", "connected", 1, 0, VendorModels: snapshot),
                    StatusIpcJsonContext.Default.DaemonInfoDto);
                var back = JsonSerializer.Deserialize(json, StatusIpcJsonContext.Default.DaemonInfoDto)!;
                if (back.VendorModels!["pi"].Length is not (0 or 2000))
                    throw new InvalidOperationException($"partial catalog: {back.VendorModels["pi"].Length}");
            }
        });
        orch.RefreshAdvertisedCapabilities("test");
        await orch.CapabilityRefreshForTest;
        await serializing;

        await Assert.That(config.VendorModels!["pi"].Length).IsEqualTo(2000);
    }
}
