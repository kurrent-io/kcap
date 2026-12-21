using Capacitor.App.Services;
using Capacitor.App.Services.LocalSetup;
using TUnit.Assertions.Enums;
using Capacitor.Cli.Core;

namespace Capacitor.App.Tests.Unit.Services;

public class KcapCliTests {
    sealed class FakeProcessRunner : IProcessRunner {
        public string? SeenFileName;
        public string[]? SeenArgs;
        public RunOptions? SeenOptions;
        public Func<CancellationToken, Task<ProcessResult>>? Behavior;

        public Task<ProcessResult> RunAsync(string fileName, string[] args, RunOptions options, CancellationToken ct) {
            SeenFileName = fileName;
            SeenArgs     = args;
            SeenOptions  = options;
            return (Behavior ?? (_ => Task.FromResult(new ProcessResult(0, "", "", false))))(ct);
        }

        public IReadOnlyList<StreamedLine> ScriptedStreamLines = [];
        public int ScriptedStreamExit;
        public CancellationToken SeenStreamingToken;

        public Task<StreamingResult> RunStreamingAsync(string fileName, string[] args, RunOptions options,
                Action<StreamedLine> onLine, CancellationToken ct) {
            SeenStreamingToken = ct;
            SeenFileName = fileName;
            SeenArgs     = args;
            SeenOptions  = options;
            foreach (var line in ScriptedStreamLines) onLine(line);
            return Task.FromResult(new StreamingResult(ScriptedStreamExit, false, ScriptedStreamLines));
        }
    }

    /// <summary>A child that prints <paramref name="stdout"/> and <paramref name="stderr"/> as streamed lines and exits.</summary>
    static FakeProcessRunner Streaming(int exit, string stdout, string stderr = "") => new() {
        ScriptedStreamExit  = exit,
        ScriptedStreamLines = [
            new StreamedLine(ProcessStreamKind.Stdout, stdout),
            .. stderr.Length > 0 ? [new StreamedLine(ProcessStreamKind.Stderr, stderr)] : Array.Empty<StreamedLine>(),
        ],
    };

    const string CanonicalServer = "https://cap.example.com:443";

    static KcapCli MakeCli(FakeProcessRunner runner, string? terminalPath = null, string? canonicalServer = CanonicalServer) =>
        new(runner, "kcap", "daemon-a", "work", _ => Task.FromResult(terminalPath), canonicalServer);

    [Test]
    public async Task Session_hide_and_disable_name_the_session_and_skip_the_update_check() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "", "", false)) };
        var cli = MakeCli(runner);

        await cli.HideSessionAsync("abc", CancellationToken.None);
        await Assert.That(runner.SeenArgs).IsEquivalentTo(["hide", "abc", "--no-update-check"], CollectionOrdering.Matching);

        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);

        await cli.DisableSessionAsync("abc", CancellationToken.None);
        await Assert.That(runner.SeenArgs).IsEquivalentTo(["disable", "abc", "--no-update-check"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);
    }

    /// Without a server to name, the CLI could not refuse a repointed profile, so nothing is spawned.
    [Test]
    public async Task Session_changes_without_an_app_server_spawn_nothing() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "", "", false)) };
        var cli = MakeCli(runner, canonicalServer: null);

        var result = await cli.DisableSessionAsync("abc", CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(runner.SeenArgs).IsNull();
    }

    [Test]
    public async Task VersionAsync_builds_argv_and_parses_stdout() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "kcap 9.9.9\n", "", false)) };
        var cli = MakeCli(runner);

        var version = await cli.VersionAsync(CancellationToken.None);

        await Assert.That(version).IsEqualTo("9.9.9");
        await Assert.That(runner.SeenArgs).IsEquivalentTo(["--version", "--no-update-check"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task VersionAsync_nonzero_exit_is_null() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(1, "kcap 9.9.9\n", "", false)) };
        var cli = MakeCli(runner);

        await Assert.That(await cli.VersionAsync(CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task VersionAsync_timed_out_is_null() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "kcap 9.9.9\n", "", true)) };
        var cli = MakeCli(runner);

        await Assert.That(await cli.VersionAsync(CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task ServiceStatusAsync_argv_and_parses_every_field_including_nulls() {
        const string json = """
            {"service_id":"default","unit_present":true,"state":"running","binary_path":null,"install_binary_path":"/usr/local/bin/kcap-daemon","job_pid":111,"daemon_pid":111,"txn_marker":false,"txn_active":true}
            """;
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, json, "", false)) };
        var cli = MakeCli(runner);

        var snapshot = await cli.ServiceStatusAsync(CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "status", "--name", "daemon-a", "--json"], CollectionOrdering.Matching);
        await Assert.That(snapshot).IsEqualTo(new ServiceSnapshot(
            "default", true, "running", null, "/usr/local/bin/kcap-daemon", 111, 111, false, true));
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ServiceStatusAsync_all_null_optional_fields() {
        const string json = """
            {"service_id":"default","unit_present":false,"state":"not_installed","binary_path":null,"install_binary_path":null,"job_pid":null,"daemon_pid":null,"txn_marker":false,"txn_active":false}
            """;
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, json, "", false)) };
        var cli = MakeCli(runner);

        var snapshot = await cli.ServiceStatusAsync(CancellationToken.None);

        await Assert.That(snapshot).IsEqualTo(new ServiceSnapshot(
            "default", false, "not_installed", null, null, null, null, false, false));
    }

    [Test]
    public async Task ServiceStatusAsync_nonzero_exit_is_null() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(1, "", "boom", false)) };
        var cli = MakeCli(runner);

        await Assert.That(await cli.ServiceStatusAsync(CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task ServiceStatusAsync_garbage_stdout_is_null() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "not json", "", false)) };
        var cli = MakeCli(runner);

        await Assert.That(await cli.ServiceStatusAsync(CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task ServiceStatusAsync_timed_out_is_null() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "not read anyway", "", true)) };
        var cli = MakeCli(runner);

        await Assert.That(await cli.ServiceStatusAsync(CancellationToken.None)).IsNull();
        // Confirms the query is actually bounded — a hung `launchctl print` must not be able to
        // block this forever and deadlock the per-mutation gate.
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ServiceStartVerifiedAsync_argv_and_timeout() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.ServiceStartVerifiedAsync(CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "start", "--name", "daemon-a", "--verify"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(60) + BootExtension);
    }

    /// <summary>A Windows verify waits out a daemon still probing vendor CLIs, so the app must outlast it.</summary>
    static readonly TimeSpan BootExtension = OperatingSystem.IsWindows() ? TimeSpan.FromSeconds(70) : TimeSpan.Zero;

    [Test]
    public async Task ServiceInstallVerifiedAsync_argv_includes_profile_verify_and_replace() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.ServiceInstallVerifiedAsync(replace: true, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "install", "--name", "daemon-a", "--profile", "work", "--verify", "--replace"],
            CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(60) + BootExtension);
    }

    [Test]
    public async Task Rename_forwards_retire_and_allows_both_transaction_budgets() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "--retire ID", "", false)) };
        await MakeCli(runner).ServiceInstallVerifiedAsync(true, CancellationToken.None, "old-name");
        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "install", "--name", "daemon-a", "--profile", "work", "--verify", "--replace", "--retire", "old-name"],
            CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(150) + BootExtension);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Rename_refuses_an_older_or_unresponsive_cli_without_installing(bool timedOut) {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, "service install --replace --verify", "", timedOut)) };
        var result = await MakeCli(runner).ServiceInstallVerifiedAsync(true, CancellationToken.None, "old-name");
        await Assert.That(runner.SeenArgs).IsEquivalentTo(["daemon", "--help", "--no-update-check"], CollectionOrdering.Matching);
        await Assert.That(result.ExitCode).IsEqualTo(VerifyExitCodes.RetireRefused);
        await Assert.That(result.Stderr).Contains("cli_unsupported");
    }

    [Test]
    public async Task Retire_without_replace_never_spawns() {
        var runner = new FakeProcessRunner();
        await Assert.ThrowsAsync<ArgumentException>(() => MakeCli(runner).ServiceInstallVerifiedAsync(false, CancellationToken.None, "old-name"));
        await Assert.That(runner.SeenFileName).IsNull();
    }

    const string SwitchHelp = "--retire ID [--retire-profile P]] [--activate]";

    [Test]
    public async Task A_same_id_switch_adds_activate_and_no_retire_flags_with_the_activation_budget() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, SwitchHelp, "", false)) };

        await MakeCli(runner).ServiceInstallVerifiedAsync(true, CancellationToken.None, activate: true);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "install", "--name", "daemon-a", "--profile", "work", "--verify", "--replace", "--activate"],
            CollectionOrdering.Matching);
        // The rename's own budget, plus the 30 s the CLI may wait on the outgoing profile's token lock first.
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(180) + BootExtension);
    }

    [Test]
    public async Task A_cross_id_switch_forwards_all_three_flags() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, SwitchHelp, "", false)) };

        await MakeCli(runner).ServiceInstallVerifiedAsync(true, CancellationToken.None, "old-name", "previous", activate: true);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "install", "--name", "daemon-a", "--profile", "work", "--verify", "--replace",
             "--retire", "old-name", "--retire-profile", "previous", "--activate"],
            CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(180) + BootExtension);
    }

    /// A CLI downgraded or repointed since the preflight is caught at dispatch: each flag the request
    /// emits must be in that executable's own help, or nothing is installed.
    [Test]
    [Arguments("--retire ID [--retire-profile P]]", false)]
    [Arguments("--retire ID [--activate]", true)]
    public async Task A_cli_missing_a_switch_flag_at_dispatch_is_refused_without_installing(string help, bool crossId) {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, help, "", false)) };

        var result = crossId
            ? await MakeCli(runner).ServiceInstallVerifiedAsync(true, CancellationToken.None, "old-name", "previous", activate: true)
            : await MakeCli(runner).ServiceInstallVerifiedAsync(true, CancellationToken.None, activate: true);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(["daemon", "--help", "--no-update-check"], CollectionOrdering.Matching);
        await Assert.That(result.ExitCode).IsEqualTo(VerifyExitCodes.RetireRefused);
        await Assert.That(result.Stderr).IsEqualTo("retire_reason=cli_unsupported");
    }

    [Test]
    [Arguments("  install [--retire ID [--retire-profile P]] [--activate]", "--retire", true)]
    [Arguments("  install [--retire-profile P] [--activate]", "--retire", false)]
    [Arguments("  install [--retire-profile P]", "--retire-profile", true)]
    [Arguments("  install [--activated]", "--activate", false)]
    public async Task A_help_flag_check_matches_whole_options_only(string help, string flag, bool names) {
        await Assert.That(KcapCli.NamesOption(help, flag)).IsEqualTo(names);
    }

    [Test]
    public async Task Activate_without_replace_never_spawns() {
        var runner = new FakeProcessRunner();
        await Assert.ThrowsAsync<ArgumentException>(() => MakeCli(runner).ServiceInstallVerifiedAsync(false, CancellationToken.None, activate: true));
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task ServiceInstallVerifiedAsync_without_replace_omits_the_flag() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "install", "--name", "daemon-a", "--profile", "work", "--verify"],
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task DetachedStartAsync_with_boot_attempt_id_stamps_it_verbatim() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.DetachedStartAsync("boot-attempt-123", CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "start", "-d", "--name", "daemon-a"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.BootAttemptVar]).IsEqualTo("boot-attempt-123");
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(75));
        await Assert.That(runner.SeenOptions!.TimeoutKill).IsEqualTo(TimeoutKillScope.ProcessOnly);
        await Assert.That(runner.SeenOptions!.CancelMode).IsEqualTo(CancelMode.AbandonWait);
    }

    [Test]
    public async Task DetachedStartAsync_with_null_CliPath_returns_exit_127_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.DetachedStartAsync("boot-attempt-123", CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(127);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    // Every spawn (read-only or mutating) carries the telemetry-suppression marker — Plan A's
    // Program.cs consumes and removes it before dispatch.
    [Test]
    public async Task Every_call_carries_the_app_spawn_no_telemetry_marker() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.VersionAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");

        await cli.ServiceStatusAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");

        await cli.ServiceStartVerifiedAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");

        await cli.DetachedStartAsync("boot-attempt-test", CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");
    }

    /// The login shell can resolve kcap to the npm shim, whose `#!/usr/bin/env node` line needs the
    /// terminal's PATH that a GUI app does not inherit.
    [Test]
    public async Task Every_call_carries_the_terminal_path_once_the_probe_knows_it() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, terminalPath: "/opt/homebrew/bin:/usr/bin:/bin");

        await cli.VersionAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");

        await cli.ServiceStatusAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");

        await cli.SupportsServiceRetireAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");

        await cli.ServiceStartVerifiedAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");

        await cli.ServiceReloadAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");

        await cli.DetachedStartAsync("boot-attempt-test", CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");

        await cli.PluginInstallAsync(null, CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  ")]
    public async Task An_unknown_or_empty_terminal_path_leaves_PATH_out_of_the_overlay(string? terminalPath) {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, terminalPath: terminalPath);

        await cli.VersionAsync(CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey("PATH")).IsFalse();
    }

    [Test]
    public async Task Mutation_calls_carry_the_consent_seed_and_server_expectation_overlays() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.ServiceStartVerifiedAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ConsentSeedDefaultVar]).IsEqualTo("prompt");
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ConsentSeedDefaultVar]).IsEqualTo("prompt");
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);

        await cli.DetachedStartAsync("boot-attempt-test", CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ConsentSeedDefaultVar]).IsEqualTo("prompt");
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);
    }

    [Test]
    public async Task Status_and_version_calls_never_carry_the_seed_or_expectation_overlays() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.VersionAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ConsentSeedDefaultVar)).IsFalse();
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ExpectServerUrlVar)).IsFalse();

        await cli.ServiceStatusAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ConsentSeedDefaultVar)).IsFalse();
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ExpectServerUrlVar)).IsFalse();
    }

    // Mutations are action-scoped (the lane always binds a server); a null canonicalServer here is
    // a construction bug, so it throws before touching the runner at all — never a degraded result.
    [Test]
    public async Task ServiceStartVerifiedAsync_with_null_canonicalServer_throws_before_any_spawn() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, canonicalServer: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cli.ServiceStartVerifiedAsync(CancellationToken.None));
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task ServiceInstallVerifiedAsync_with_null_canonicalServer_throws_before_any_spawn() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, canonicalServer: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None));
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task DetachedStartAsync_with_null_canonicalServer_throws_before_any_spawn() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, canonicalServer: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cli.DetachedStartAsync("boot-attempt-123", CancellationToken.None));
        await Assert.That(runner.SeenFileName).IsNull();
    }

    // The overlay is additive-only over the documented keys — it must never carry the user's own
    // KCAP_TELEMETRY choice (or anything else ambient) onto a child spawn.
    [Test]
    public async Task Read_only_overlay_carries_only_the_documented_keys() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.VersionAsync(CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!.Keys).IsEquivalentTo(
            ["KCAP_PROFILE", KcapCli.SpawnNoTelemetryVar], CollectionOrdering.Any);
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey("KCAP_TELEMETRY")).IsFalse();
    }

    [Test]
    public async Task Mutation_overlay_carries_only_the_documented_keys() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.ServiceStartVerifiedAsync(CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!.Keys).IsEquivalentTo(
            ["KCAP_PROFILE", KcapCli.SpawnNoTelemetryVar, KcapCli.ConsentSeedDefaultVar, KcapCli.ExpectServerUrlVar],
            CollectionOrdering.Any);
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey("KCAP_TELEMETRY")).IsFalse();
    }

    [Test]
    public async Task Every_call_carries_the_pinned_profile() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, terminalPath: null);

        await cli.VersionAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");

        await cli.ServiceStatusAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");

        await cli.ServiceStartVerifiedAsync(CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");

        await cli.DetachedStartAsync("boot-attempt-test", CancellationToken.None);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
    }

    [Test]
    public async Task ServiceInstallVerifiedAsync_carries_the_resolved_terminal_path() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, terminalPath: "/usr/bin:/bin");

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!["PATH"]).IsEqualTo("/usr/bin:/bin");
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
    }

    [Test]
    public async Task ServiceInstallVerifiedAsync_omits_path_overlay_when_the_probe_resolves_unknown() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, terminalPath: null);

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey("PATH")).IsFalse();
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
    }

    [Test]
    public async Task ServiceInstallVerifiedAsync_with_no_resolver_omits_path_overlay() {
        var runner = new FakeProcessRunner();
        var cli = new KcapCli(runner, "kcap", "daemon-a", "work", terminalPathAsync: null, CanonicalServer);

        await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey("PATH")).IsFalse();
    }

    // The probe is queried lazily, per install call, with the mutation's own token — never a
    // detached/None token that could outlive the caller's cancellation.
    [Test]
    public async Task ServiceInstallVerifiedAsync_resolves_the_path_with_the_calls_own_cancellation_token() {
        var runner = new FakeProcessRunner();
        CancellationToken? seenToken = null;
        var cli = new KcapCli(runner, "kcap", "daemon-a", "work", ct => {
            seenToken = ct;
            return Task.FromResult<string?>("/usr/bin:/bin");
        }, CanonicalServer);
        using var cts = new CancellationTokenSource();

        await cli.ServiceInstallVerifiedAsync(replace: false, cts.Token);

        await Assert.That(seenToken).IsEqualTo(cts.Token);
    }

    [Test]
    public async Task Every_call_targets_the_resolved_cli_path() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.VersionAsync(CancellationToken.None);

        await Assert.That(runner.SeenFileName).IsEqualTo("kcap");
    }

    // A broken KCAP_APP_CLI_PATH leaves CliPath null, which the app treats as "no CLI": every
    // call must degrade the same honest way instead of crashing whichever caller hits it.
    static KcapCli MakeCliWithNullPath(FakeProcessRunner runner) =>
        new(runner, null, "daemon-a", "work", _ => Task.FromResult<string?>(null), CanonicalServer);

    [Test]
    public async Task VersionAsync_with_null_CliPath_returns_null_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        await Assert.That(await cli.VersionAsync(CancellationToken.None)).IsNull();
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task ServiceStatusAsync_with_null_CliPath_returns_null_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        await Assert.That(await cli.ServiceStatusAsync(CancellationToken.None)).IsNull();
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task ServiceStartVerifiedAsync_with_null_CliPath_returns_exit_127_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.ServiceStartVerifiedAsync(CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(127);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task ServiceInstallVerifiedAsync_with_null_CliPath_returns_exit_127_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.ServiceInstallVerifiedAsync(replace: false, CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(127);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task PluginInstallAsync_null_vendor_flag_is_the_flagless_claude_default() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.PluginInstallAsync(null, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(["plugin", "install"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task PluginInstallAsync_with_vendor_flag_appends_it() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.PluginInstallAsync("--codex", CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(["plugin", "install", "--codex"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task PluginInstallAsync_env_overlay_carries_profile_and_no_telemetry_but_not_mutation_keys() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.PluginInstallAsync(null, CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ConsentSeedDefaultVar)).IsFalse();
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ExpectServerUrlVar)).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments("--codex")]
    [Arguments("--opencode")]
    public async Task Plugin_remove_targets_the_harness_and_keeps_the_profile_and_terminal_environment(string? flag) {
        var runner = new FakeProcessRunner();
        await MakeCli(runner, terminalPath: "/opt/homebrew/bin:/usr/bin:/bin").PluginRemoveAsync(flag, CancellationToken.None);
        string[] expected = flag is null ? ["plugin", "remove"] : ["plugin", "remove", flag];
        await Assert.That(runner.SeenArgs).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(60));
        await Assert.That(runner.SeenOptions.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions.EnvOverlay[KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");
        await Assert.That(runner.SeenOptions.EnvOverlay["PATH"]).IsEqualTo("/opt/homebrew/bin:/usr/bin:/bin");
    }

    public static IEnumerable<Func<(MutationVerb Verb, AccountArgs Args, string[] Expected)>> AccountVerbArgv() {
        yield return () => (MutationVerb.AccountAdd, new AccountArgs("codex", "/Users/me/.codex-work", null, null),
            ["accounts", "add", "codex", "/Users/me/.codex-work", "--json"]);
        yield return () => (MutationVerb.AccountRemove, new AccountArgs(null, null, "abcd1234", null), ["accounts", "remove", "abcd1234", "--json"]);
        yield return () => (MutationVerb.AccountRename, new AccountArgs(null, null, "abcd1234", "Work account"),
            ["accounts", "rename", "abcd1234", "Work account", "--json"]);
        yield return () => (MutationVerb.AccountRewire, new AccountArgs(null, null, "abcd1234", null), ["accounts", "rewire", "abcd1234", "--json"]);
        yield return () => (MutationVerb.AccountRewire, new AccountArgs(null, null, null, null), ["accounts", "rewire", "--json"]);
        yield return () => (MutationVerb.AccountRefresh, new AccountArgs(null, null, "abcd1234", null), ["accounts", "refresh", "abcd1234", "--json"]);
    }

    [Test]
    [MethodDataSource(nameof(AccountVerbArgv))]
    public async Task Account_verbs_spell_their_argv_with_json(MutationVerb verb, AccountArgs args, string[] expected) {
        var runner = new FakeProcessRunner();

        await MakeCli(runner).AccountsAsync(verb, args, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task Account_verbs_run_without_a_canonical_server() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner, terminalPath: "/opt/homebrew/bin:/usr/bin:/bin", canonicalServer: null);

        await cli.AccountsAsync(MutationVerb.AccountRewire, new AccountArgs(null, null, null, null), CancellationToken.None);

        await Assert.That(runner.SeenFileName).IsEqualTo("kcap");
        await Assert.That(runner.SeenOptions!.EnvOverlay!.Keys).IsEquivalentTo(
            ["KCAP_PROFILE", KcapCli.SpawnNoTelemetryVar, "PATH"], CollectionOrdering.Any);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
    }

    [Test]
    public async Task PluginInstallAsync_with_null_CliPath_returns_exit_127_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.PluginInstallAsync(null, CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(127);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task ImportAsync_everything_scope_with_two_vendor_flags_builds_argv_in_order() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        var request = new ImportRequest(ImportScopeChoice.Everything, null, ["--codex", "--cursor"]);

        await cli.ImportAsync(request, _ => { }, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["import", "--all", "--yes", "--codex", "--cursor"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ImportAsync_org_scope_builds_argv() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        var request = new ImportRequest(ImportScopeChoice.Org, "my-org", []);

        await cli.ImportAsync(request, _ => { }, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["import", "--org", "my-org", "--yes"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ImportAsync_repo_scope_builds_argv() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        var request = new ImportRequest(ImportScopeChoice.Repo, "my-org/my-repo", []);

        await cli.ImportAsync(request, _ => { }, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["import", "--repo", "my-org/my-repo", "--yes"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ImportAsync_names_each_repository_and_folder_in_one_selection() {
        var runner      = new FakeProcessRunner();
        var cli         = MakeCli(runner);
        var withRepos   = new ImportRequest(ImportScopeChoice.Repo, null, [], ["a/one", "b/two"], Folders: ["/w/scratch"]);
        var foldersOnly = new ImportRequest(ImportScopeChoice.Repo, null, [], [], Folders: ["/w/scratch"]);

        await cli.ImportAsync(withRepos, _ => { }, CancellationToken.None);
        var both = runner.SeenArgs;
        await cli.ImportAsync(foldersOnly, _ => { }, CancellationToken.None);

        await Assert.That(both).IsEquivalentTo(
            ["import", "--repo", "a/one", "--repo", "b/two", "--folder", "/w/scratch", "--yes"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["import", "--folder", "/w/scratch", "--yes"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ImportAsync_env_overlay_carries_profile_and_no_telemetry_but_not_mutation_keys() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        var request = new ImportRequest(ImportScopeChoice.Everything, null, []);

        await cli.ImportAsync(request, _ => { }, CancellationToken.None);

        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ConsentSeedDefaultVar)).IsFalse();
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey(KcapCli.ExpectServerUrlVar)).IsFalse();
    }

    [Test]
    public async Task ImportAsync_passes_no_internal_timeout() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        var request = new ImportRequest(ImportScopeChoice.Everything, null, []);

        await cli.ImportAsync(request, _ => { }, CancellationToken.None);

        await Assert.That(runner.SeenOptions!.Timeout).IsNull();
    }

    [Test]
    public async Task ImportAsync_streams_lines_and_returns_the_scripted_result() {
        var runner = new FakeProcessRunner {
            ScriptedStreamLines = [
                new StreamedLine(ProcessStreamKind.Stdout, "importing repo one"),
                new StreamedLine(ProcessStreamKind.Stderr, "warning: skip"),
            ],
        };
        var cli = MakeCli(runner);
        var request = new ImportRequest(ImportScopeChoice.Everything, null, []);
        List<StreamedLine> seen = [];

        var result = await cli.ImportAsync(request, seen.Add, CancellationToken.None);

        await Assert.That(seen).IsEquivalentTo(runner.ScriptedStreamLines, CollectionOrdering.Matching);
        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.TimedOut).IsFalse();
    }

    [Test]
    public async Task ImportAsync_with_null_CliPath_returns_a_synthesized_no_cli_result_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);
        var request = new ImportRequest(ImportScopeChoice.Everything, null, []);

        var result = await cli.ImportAsync(request, _ => { }, CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(-1);
        await Assert.That(result.TimedOut).IsFalse();
        await Assert.That(result.Tail).IsEquivalentTo(
            [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")], CollectionOrdering.Matching);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task SetupLocalAsync_builds_argv_env_and_interrupt_with_no_timeout() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        using var interrupt = new CancellationTokenSource();

        await cli.SetupLocalAsync(new LocalEmbeddingChoice("nomic-embed-text"), _ => { }, interrupt.Token, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["setup", "--local", "--json", "--single-user", "--yes", "--embedding-model", "nomic-embed-text"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions!.EnvOverlay![KcapCli.SpawnNoTelemetryVar]).IsEqualTo("1");
        await Assert.That(runner.SeenOptions!.Interrupt).IsEqualTo(interrupt.Token);
        await Assert.That(runner.SeenOptions!.Timeout).IsNull();
        // Above the 26 min a recovery and commit can spend back to back after the interrupt.
        await Assert.That(runner.SeenOptions!.InterruptGrace).IsEqualTo(TimeSpan.FromMinutes(30));
    }

    [Test]
    public async Task SetupLocalAsync_passes_keyword_only_as_no_embeddings() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.SetupLocalAsync(LocalEmbeddingChoice.KeywordOnly, _ => { }, CancellationToken.None, CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["setup", "--local", "--json", "--single-user", "--yes", "--no-embeddings"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SetupLocalAsync_asks_for_the_windows_service_last() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.SetupLocalAsync(LocalEmbeddingChoice.KeywordOnly, _ => { }, CancellationToken.None, CancellationToken.None,
            windowsService: true);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["setup", "--local", "--json", "--single-user", "--yes", "--no-embeddings", "--windows-service"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task LocalFetchAsync_streams_json_and_stops_through_its_interrupt() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        using var interrupt = new CancellationTokenSource();

        await cli.LocalFetchAsync(_ => { }, interrupt.Token);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(["local", "fetch", "--json"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Interrupt).IsEqualTo(interrupt.Token);
        await Assert.That(runner.SeenStreamingToken.CanBeCanceled).IsFalse();
    }

    /// The caller's token bounds only the work before the spawn: a running setup stops through its
    /// interrupt, which lets the CLI roll back, never through a tree kill.
    [Test]
    public async Task SetupLocalAsync_never_hands_the_callers_token_to_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        using var caller = new CancellationTokenSource();

        await cli.SetupLocalAsync(LocalEmbeddingChoice.Default, _ => { }, CancellationToken.None, caller.Token);

        await Assert.That(runner.SeenStreamingToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task SetupLocalAsync_with_null_CliPath_returns_a_synthesized_no_cli_result() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.SetupLocalAsync(LocalEmbeddingChoice.Default, _ => { }, CancellationToken.None, CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(-1);
        await Assert.That(result.Tail).IsEquivalentTo(
            [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")], CollectionOrdering.Matching);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    public async Task LocalUpgradeAsync_builds_argv_env_and_interrupt_with_no_timeout() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        using var interrupt = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();

        await cli.LocalUpgradeAsync(_ => { }, interrupt.Token, caller.Token);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["local", "upgrade", "--json", "--no-update-check"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions!.Interrupt).IsEqualTo(interrupt.Token);
        await Assert.That(runner.SeenOptions!.Timeout).IsNull();
        // Above the 31 min a resumed upgrade and this one can spend back to back after the interrupt.
        await Assert.That(runner.SeenOptions!.InterruptGrace).IsEqualTo(TimeSpan.FromMinutes(35));
        await Assert.That(runner.SeenStreamingToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task LocalUpgradeAsync_with_null_CliPath_returns_a_synthesized_no_cli_result() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.LocalUpgradeAsync(_ => { }, CancellationToken.None, CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(-1);
        await Assert.That(result.Tail).IsEquivalentTo(
            [new StreamedLine(ProcessStreamKind.Stderr, "kcap CLI not found")], CollectionOrdering.Matching);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    [Arguments(false, false, new[] { "uninstall", "--yes", "--force", "--keep-path-links" })]
    [Arguments(true, false, new[] { "uninstall", "--yes", "--force", "--keep-path-links", "--purge-local" })]
    [Arguments(false, true, new[] { "uninstall", "--yes", "--force", "--keep-path-links", "--keep-config" })]
    [Arguments(true, true, new[] { "uninstall", "--yes", "--force", "--keep-path-links", "--keep-config" })]
    public async Task UninstallAsync_builds_argv_env_with_no_timeout(bool purgeLocal, bool keepConfig, string[] expected) {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);
        using var caller = new CancellationTokenSource();

        await cli.UninstallAsync(purgeLocal, keepConfig, _ => { }, caller.Token);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions!.Timeout).IsNull();
        await Assert.That(runner.SeenStreamingToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task LocalStartAsync_builds_argv_env_and_the_eleven_minute_bound() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.LocalStartAsync(CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(["local", "start"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromMinutes(11));
    }

    /// <summary>Status exits 1 whenever the server is not ready, which is exactly when the banner asks, so the answer is
    /// read from stdout whatever the exit code.</summary>
    [Test]
    public async Task LocalStatusAsync_reads_a_not_ready_status_from_stdout() {
        var line = Cli.Core.LocalEdition.LocalStatusJson.From(false, "Not running.", [],
            new(Cli.Core.LocalEdition.LocalServerCondition.Restarting, 9473)).Render();
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(1, line + "\n", "", false)) };
        var cli = MakeCli(runner);

        var reading = await cli.LocalStatusAsync(CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(["local", "status", "--json"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay!["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(reading!.Condition).IsEqualTo(Cli.Core.LocalEdition.LocalServerCondition.Restarting);
    }

    /// <summary>A CLI that predates the flag prints usage, and a timed-out one may print half a line: neither is a status.</summary>
    [Test]
    [Arguments(1, "kcap local status takes no arguments: --json\n", false)]
    [Arguments(0, "{\"ready\":false,\"headline\":\"x\",\"condition\":\"restarting\",\"notes\":[]}", true)]
    public async Task LocalStatusAsync_is_null_without_a_status_it_can_trust(int exitCode, string stdout, bool timedOut) {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(exitCode, stdout, "", timedOut)) };

        await Assert.That(await MakeCli(runner).LocalStatusAsync(CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task LocalStartAsync_with_null_CliPath_returns_127_without_calling_the_runner() {
        var runner = new FakeProcessRunner();
        var cli = MakeCliWithNullPath(runner);

        var result = await cli.LocalStartAsync(CancellationToken.None);

        await Assert.That(result.ExitCode).IsEqualTo(127);
        await Assert.That(runner.SeenFileName).IsNull();
    }

    [Test]
    [Arguments("\"loaded_spawn_type\":\"adaptive\",", "adaptive")]
    [Arguments("\"loaded_spawn_type\":null,", null)]
    [Arguments("", null)]
    public async Task ServiceStatusAsync_reads_the_loaded_spawn_type(string field, string? expected) {
        var json = "{\"service_id\":\"daemon-a\",\"unit_present\":true,\"state\":\"running\",\"binary_path\":\"/b\"," +
                   "\"install_binary_path\":\"/b\",\"job_pid\":7,\"daemon_pid\":7,\"txn_marker\":false,\"txn_active\":false," +
                   field + "\"unit_profile\":null}";
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, json, "", false)) };

        var snapshot = await MakeCli(runner).ServiceStatusAsync(CancellationToken.None);

        await Assert.That(snapshot!.LoadedSpawnType).IsEqualTo(expected);
    }

    [Test]
    public async Task ServiceReloadAsync_runs_the_forced_refresh_for_this_daemon() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.ServiceReloadAsync(CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "refresh", "--name", "daemon-a", "--force"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromSeconds(105));
        await Assert.That(runner.SeenOptions.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);
    }

    [Test]
    [Arguments(true, "daemon service stop --name daemon-a --keep-agents")]
    [Arguments(false, "daemon stop --name daemon-a --keep-agents")]
    public async Task DaemonStopAsync_keeps_the_agents_and_names_the_daemon(bool supervised, string expected) {
        var runner = new FakeProcessRunner();

        await MakeCli(runner).DaemonStopAsync(supervised, CancellationToken.None);

        await Assert.That(string.Join(' ', runner.SeenArgs!)).IsEqualTo(expected);
    }

    [Test]
    public async Task RepointFromAsync_runs_the_repoint_from_the_old_install() {
        var runner = new FakeProcessRunner();
        var cli = MakeCli(runner);

        await cli.RepointFromAsync("/opt/homebrew/lib/node_modules/@kurrent/kcap", CancellationToken.None);

        await Assert.That(runner.SeenArgs).IsEquivalentTo(
            ["daemon", "service", "repoint", "--from", "/opt/homebrew/lib/node_modules/@kurrent/kcap"], CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.Timeout).IsEqualTo(TimeSpan.FromMinutes(5));
        await Assert.That(runner.SeenOptions.EnvOverlay![KcapCli.ExpectServerUrlVar]).IsEqualTo(CanonicalServer);
    }

    [Test]
    public async Task ServiceReloadAsync_without_a_cli_is_exit_127() {
        var runner = new FakeProcessRunner();
        var cli = new KcapCli(runner, null, "daemon-a", "work", _ => Task.FromResult<string?>(null), CanonicalServer);
        var result = await cli.ServiceReloadAsync(CancellationToken.None);
        await Assert.That(result.ExitCode).IsEqualTo(127);
        await Assert.That(runner.SeenArgs).IsNull();
    }

    /// <summary>A provider's key reaches the CLI in its own variable, never on the command line, where any local user
    /// could read it.</summary>
    [Test]
    public async Task Local_intelligence_carries_the_key_in_the_environment_only() {
        var runner = Streaming(0,
            """{"ok":true,"mode":"provider","vendor":"anthropic","import_outcomes":true,"backlog_session_touches_per_day":200,"resolving":["titles"]}""");

        var outcome = await MakeCli(runner).LocalIntelligenceAsync(
            Cli.Core.Setup.Intelligence.IntelligenceAnswer.Parse("anthropic")!, "claude-haiku-4-5", "sk-ant-secret", null, false, CancellationToken.None);

        await Assert.That(runner.SeenArgs!).IsEquivalentTo(
            ["local", "intelligence", "anthropic", "--model", "claude-haiku-4-5", "--no-import-outcomes", "--json", "--no-update-check"],
            CollectionOrdering.Matching);
        await Assert.That(string.Join(' ', runner.SeenArgs!)).DoesNotContain("sk-ant-secret");
        await Assert.That(runner.SeenOptions!.EnvOverlay!["ANTHROPIC_API_KEY"]).IsEqualTo("sk-ant-secret");
        await Assert.That(((Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Applied)outcome).Response.Vendor).IsEqualTo("anthropic");
    }

    [Test]
    public async Task Local_intelligence_names_cohere_s_own_endpoint_and_sends_no_blank_key() {
        var runner = Streaming(0,
            """{"ok":true,"mode":"provider","vendor":"cohere","import_outcomes":true,"backlog_session_touches_per_day":200,"resolving":["titles"]}""");

        await MakeCli(runner).LocalIntelligenceAsync(
            Cli.Core.Setup.Intelligence.IntelligenceAnswer.Parse("cohere")!, null, "", " https://cohere.internal ", null, CancellationToken.None);

        await Assert.That(runner.SeenArgs!).IsEquivalentTo(
            ["local", "intelligence", "cohere", "--base-url", "https://cohere.internal", "--json", "--no-update-check"],
            CollectionOrdering.Matching);
        await Assert.That(runner.SeenOptions!.EnvOverlay!.ContainsKey("COHERE_API_KEY")).IsFalse();
    }

    [Test]
    public async Task Local_intelligence_reads_a_refusal_and_a_failure() {
        var refused = Streaming(2, """{"ok":false,"error":"not_offered"}""");
        var failed  = Streaming(1, """{"ok":false,"error":"Could not reach"}""");
        var garbled = Streaming(0, "not json", "boom");
        var none    = Cli.Core.Setup.Intelligence.IntelligenceAnswer.None;

        await Assert.That(await MakeCli(refused).LocalIntelligenceAsync(none, null, null, null, null, CancellationToken.None))
            .IsEqualTo(new Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Refused("not_offered"));
        await Assert.That(await MakeCli(failed).LocalIntelligenceAsync(none, null, null, null, null, CancellationToken.None))
            .IsEqualTo(new Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Failed("Could not reach"));
        await Assert.That(await MakeCli(garbled).LocalIntelligenceAsync(none, null, null, null, null, CancellationToken.None))
            .IsTypeOf<Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Failed>();
        await Assert.That(refused.SeenArgs!).DoesNotContain("--model");
    }

    /// <summary>Moving search off Cohere can download the built-in model and restart the server, so the call has no
    /// deadline: it stops only when the caller asks, with the grace setup has to finish</summary>
    [Test]
    public async Task Local_intelligence_has_no_deadline_and_stops_only_when_asked() {
        var runner = Streaming(0, """{"ok":true,"mode":"none","import_outcomes":true,"backlog_session_touches_per_day":200,"resolving":[]}""");
        using var stop = new CancellationTokenSource();

        await MakeCli(runner).LocalIntelligenceAsync(Cli.Core.Setup.Intelligence.IntelligenceAnswer.None, null, null, null, null, stop.Token);

        await Assert.That(runner.SeenOptions!.Timeout).IsNull();
        await Assert.That(runner.SeenOptions!.Interrupt).IsEqualTo(stop.Token);
        await Assert.That(runner.SeenOptions!.InterruptGrace).IsGreaterThan(TimeSpan.Zero);
    }

    /// <summary>An answer stored while search could not move off Cohere still reads as applied, carrying the kind of
    /// failure; the detail stays out of the outcome the UI words its message from</summary>
    [Test]
    public async Task Local_intelligence_reads_a_search_that_could_not_be_reset() {
        var runner = Streaming(3,
            """{"ok":true,"mode":"none","import_outcomes":true,"backlog_session_touches_per_day":200,"resolving":[],"search_error":"Could not read https://bundles.test/x: down","search_error_kind":"lookup_failed"}""");

        var outcome = await MakeCli(runner).LocalIntelligenceAsync(
            Cli.Core.Setup.Intelligence.IntelligenceAnswer.None, null, null, null, null, CancellationToken.None);

        await Assert.That(outcome).IsTypeOf<Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Applied>();
        await Assert.That(((Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome.Applied)outcome).SearchNotReset)
            .IsEqualTo(Cli.Core.Setup.Intelligence.SearchResetFailure.LookupFailed);
    }

    /// <summary>The settings travel as the command writes them, through the same serializer, into the outcome the tab
    /// reads; an applied answer's line still reads as applied.</summary>
    [Test]
    public async Task Local_intelligence_status_reads_the_settings_the_command_writes() {
        var settings = new Cli.Core.Setup.Intelligence.IntelligenceSettings(
            "provider", null, "openai", "gpt-6-luna", false, true, 500, false, ["titles"]);
        var line = System.Text.Json.JsonSerializer.Serialize(Cli.Core.Setup.Intelligence.IntelligenceCliLine.From(settings),
            Cli.Core.Setup.Intelligence.IntelligenceCliJsonContext.Default.IntelligenceCliLine);
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(0, line + "\n", "", false)) };

        var outcome = await MakeCli(runner).LocalIntelligenceStatusAsync(CancellationToken.None);

        await Assert.That(runner.SeenArgs!).IsEquivalentTo(
            ["local", "intelligence", "status", "--json", "--no-update-check"], CollectionOrdering.Matching);
        var read = ((Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome.Read)outcome).Settings;
        await Assert.That(read with { Resolving = settings.Resolving }).IsEqualTo(settings);
        await Assert.That(read.Resolving).IsEquivalentTo(["titles"]);

        var applied = Cli.Core.Setup.Intelligence.IntelligenceCliLine.From(new Cli.Core.Setup.Intelligence.IntelligenceSetupResponse(
            "none", null, null, true, 300, []));
        await Assert.That(applied.ReadSettings).IsNull();
        await Assert.That(applied.Applied).IsNotNull();
    }

    [Test]
    public async Task Local_intelligence_preferences_pass_only_what_was_given_and_read_a_refusal() {
        var runner = new FakeProcessRunner { Behavior = _ => Task.FromResult(new ProcessResult(2, """{"ok":false,"error":"needs_update"}""", "", false)) };

        var outcome = await MakeCli(runner).LocalIntelligencePreferencesAsync(null, 750, CancellationToken.None);

        await Assert.That(runner.SeenArgs!).IsEquivalentTo(
            ["local", "intelligence", "--daily-limit", "750", "--json", "--no-update-check"], CollectionOrdering.Matching);
        await Assert.That(outcome).IsEqualTo<Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome>(
            new Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome.Refused("needs_update"));
    }
}
