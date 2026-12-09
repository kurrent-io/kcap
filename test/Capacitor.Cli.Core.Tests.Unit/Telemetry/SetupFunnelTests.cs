using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class SetupFunnelTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    TelemetryProbe StartCapturing(TimeProvider? time = null) => TelemetryProbe.Live("setup", Config.Root, time: time);

    /// <summary>An ordered funnel converts on step order, so the sequence is compared in order.</summary>
    [Test]
    public async Task Happy_path_emits_the_full_sequence() {
        var probe  = StartCapturing();
        var funnel = probe.Funnel;

        funnel.Started(hasExistingProfile: false, serverUrlProvided: false, noPrompt: false);
        funnel.SigninStarted(SigninMode.Browser, SigninProvider.WorkOS);
        funnel.SigninFinished(EventResult.Success, SigninProvider.WorkOS, null, hasWorkspace: false);
        funnel.WorkspaceOffered();
        funnel.WorkspaceAnswered(WorkspaceChoice.Create);
        funnel.WorkspaceFinished(EventResult.Success, null);
        funnel.Finished(EventResult.Success, TelemetryEdition.Cloud, null, agentsConfigured: 3);

        await Assert.That(probe.Names).IsEquivalentTo(new[] {
            "setup_started", "setup_signin_started", "setup_signin_finished", "setup_workspace_offered",
            "setup_workspace_answered", "setup_workspace_finished", "setup_finished",
        }, CollectionOrdering.Matching);
        await Assert.That(probe.Only("setup_signin_finished").Properties["has_workspace"]!.GetValue<bool>()).IsFalse();
        var finished = probe.Only("setup_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo("success");
        await Assert.That(finished["edition"]!.GetValue<string>()).IsEqualTo("cloud");
        await Assert.That(finished["agents_configured"]!.GetValue<int>()).IsEqualTo(3);
    }

    [Test]
    [Arguments("GitHubApp", "github")]
    [Arguments("github", "github")]
    [Arguments("GITHUB", "github")]
    [Arguments("WorkOS", "workos")]
    [Arguments("workos", "workos")]
    [Arguments("None", "other")]
    [Arguments("/Users/x", "other")]
    public async Task Mappings_sign_in_provider(string provider, string wire) =>
        await Assert.That(SigninProviders.From(provider).Wire()).IsEqualTo(wire);

    [Test]
    [Arguments("invalid", "invalid_name")]
    [Arguments("blocked", "invalid_name")]
    [Arguments("taken", "name_taken")]
    [Arguments("unavailable", "name_taken")]
    [Arguments("conflict", "name_taken")]
    [Arguments("reserved", "name_reserved")]
    [Arguments("invite_required", "invite_required")]
    [Arguments("invalid_code", "invalid_code")]
    [Arguments("code_exhausted", "code_exhausted")]
    [Arguments("free_unavailable", "free_unavailable")]
    [Arguments("forbidden", "forbidden")]
    [Arguments("unreachable", "unreachable")]
    [Arguments("availability_unreachable", "unreachable")]
    [Arguments("poll_timeout", "timeout")]
    [Arguments("http_5xx", "server_error")]
    [Arguments("active_no_org", "server_error")]
    [Arguments("provisioning_failed", "server_error")]
    [Arguments("http_4xx", "other")]
    [Arguments("not_found", "other")]
    [Arguments("invalid_request", "other")]
    [Arguments("slug_too_short_for_acme", "other")]
    [Arguments("/Users/x", "other")]
    public async Task Mappings_workspace_error(string reason, string wire) =>
        await Assert.That(WorkspaceErrors.From(reason).Wire()).IsEqualTo(wire);

    [Test]
    [Arguments("cli_missing", "cli_missing")]
    [Arguments("spawn_failed", "spawn_failed")]
    [Arguments("no_failure_line", "no_failure_line")]
    [Arguments("other", "other")]
    [Arguments("/Users/x", "other")]
    public async Task Mappings_local_install_error(string code, string wire) =>
        await Assert.That(LocalInstallErrors.From(code).Wire()).IsEqualTo(wire);

    /// <summary>Every failure code the installer can send keeps its own value.</summary>
    [Test]
    public async Task Mappings_local_install_error_keep_every_installer_code() {
        var codes = Enum.GetValues<LocalInstallFailureCode>().Select(c => c.Wire()).ToList();

        await Assert.That(codes.Count).IsEqualTo(23);
        await Assert.That(codes.Where(c => LocalInstallErrors.From(c).Wire() != c)).IsEmpty();
    }

    [Test]
    public async Task Durations_are_buckets() {
        var time  = new FakeTimeProvider();
        var probe = StartCapturing(time);

        probe.Funnel.Started(false, false, false);
        time.Advance(TimeSpan.FromSeconds(3));
        probe.Funnel.Finished(EventResult.Success, TelemetryEdition.Local, null, 0);

        var props = probe.Only("setup_finished").Properties;
        await Assert.That(props["duration_bucket"]!.GetValue<string>()).IsEqualTo("1_5s");
        await Assert.That(props.ContainsKey("duration_ms")).IsFalse();
    }

    /// <summary>A run reports its end once, and only a run that started reports one.</summary>
    [Test]
    public async Task Finished_is_sent_once_per_started_run() {
        var probe = StartCapturing();

        probe.Funnel.Finished(EventResult.Success, TelemetryEdition.None, null, 0);
        probe.Funnel.Started(false, false, false);
        probe.Funnel.Finished(EventResult.Error, TelemetryEdition.None, null, 0);
        probe.Funnel.Finished(EventResult.Success, TelemetryEdition.None, null, 0);
        probe.Funnel.Interrupted(130);

        await Assert.That(probe.Only("setup_finished").Properties["result"]!.GetValue<string>()).IsEqualTo("error");
    }

    /// <summary>An interrupt exits without running <c>finally</c>; the exit handler still ends an open run.</summary>
    [Test]
    [Arguments(130, "cancelled")]
    [Arguments(1, "error")]
    public async Task An_open_run_ends_with_the_process(int exitCode, string result) {
        var probe = StartCapturing();

        probe.Funnel.Started(false, false, false);
        probe.Funnel.Interrupted(exitCode);

        await Assert.That(probe.Only("setup_finished").Properties["result"]!.GetValue<string>()).IsEqualTo(result);
    }

    /// <summary>A process ending during a discovery sign-in ends it ahead of the run's own end, with its provider and
    /// nothing else: an interrupt or a clean exit as cancelled, a crash as failed. A login, which opens no run, still ends its sign-in.</summary>
    [Test]
    [Arguments(true, 130, "cancelled", null)]
    [Arguments(false, 130, "cancelled", null)]
    [Arguments(true, 0, "cancelled", null)]
    [Arguments(true, 1, "error", "failed")]
    [Arguments(false, 1, "error", "failed")]
    public async Task An_exit_ends_an_open_sign_in_before_the_run(bool setup, int exitCode, string result, string? errorKind) {
        var probe = StartCapturing();
        if (setup) probe.Funnel.Started(false, false, false);
        probe.Funnel.SigninStarted(SigninMode.Browser, SigninProvider.GitHub);

        probe.Funnel.Interrupted(exitCode);
        probe.Funnel.Interrupted(exitCode);

        await Assert.That(probe.Names.Where(n => n is "setup_signin_finished" or "setup_finished").ToList())
            .IsEquivalentTo(setup ? new List<string> { "setup_signin_finished", "setup_finished" } : ["setup_signin_finished"], CollectionOrdering.Matching);
        var finished = probe.Only("setup_signin_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo(result);
        await Assert.That(finished["provider"]!.GetValue<string>()).IsEqualTo("github");
        await Assert.That(finished["error_kind"]?.GetValue<string>()).IsEqualTo(errorKind);
        await Assert.That(finished.ContainsKey("has_workspace")).IsFalse();
        await Assert.That(finished.ContainsKey("duration_bucket")).IsTrue();
    }

    /// <summary>A sign-in ends once: one the run already ended is not ended again by the interrupt, and one the
    /// interrupt ended is not ended again by the run.</summary>
    [Test]
    public async Task A_sign_in_ends_once_between_the_run_and_an_interrupt() {
        var probe = StartCapturing();

        probe.Funnel.SigninStarted(SigninMode.Browser, SigninProvider.WorkOS);
        probe.Funnel.SigninFinished(EventResult.Success, SigninProvider.WorkOS, null, hasWorkspace: true);
        probe.Funnel.Interrupted(130);
        probe.Funnel.SigninStarted(SigninMode.Device, SigninProvider.WorkOS);
        probe.Funnel.Interrupted(130);
        probe.Funnel.SigninFinished(EventResult.Success, SigninProvider.WorkOS, null, hasWorkspace: true);

        await Assert.That(probe.Captured("setup_signin_finished").Select(e => e.Properties["result"]!.GetValue<string>()).ToList())
            .IsEquivalentTo(["success", "cancelled"], CollectionOrdering.Matching);
    }

    /// <summary>Every discovery result ends a started sign-in exactly once, whichever provider and however it stopped.</summary>
    [Test]
    [Arguments("github", "committed", "success//true")]
    [Arguments("github", "cancelled", "cancelled//")]
    [Arguments("github", "denied", "error/denied/")]
    [Arguments("github", "no_tenants", "success//false")]
    [Arguments("github", "other", "success//")]
    [Arguments("github", "unreachable", "error/failed/")]
    [Arguments("github", "config_unreadable", "error/failed/")]
    [Arguments("github", "profile_changed", "error/failed/")]
    [Arguments("workos", "cancelled", "cancelled//")]
    [Arguments("workos", "other", "error/failed/")]
    [Arguments("workos", "unreachable", "error/failed/")]
    public async Task Every_discovery_result_finishes_the_sign_in_once(string provider, string outcome, string expected) {
        var probe = StartCapturing();
        AuthResult result = outcome switch {
            "committed"         => new AuthResult.Committed("acme", "https://acme.kcap.ai", AuthProvider.GitHubApp, "ana", []),
            "cancelled"         => new AuthResult.Cancelled(),
            "denied"            => new AuthResult.Failed("denied", AuthFailureReason.SigninDenied),
            "no_tenants"        => new AuthResult.Failed("none", AuthFailureReason.NoTenantsFound),
            "unreachable"       => new AuthResult.Failed("down", AuthFailureReason.Unreachable),
            "config_unreadable" => new AuthResult.Failed("config", AuthFailureReason.ConfigUnreadable),
            "profile_changed"   => new AuthResult.Failed("moved", AuthFailureReason.ProfileChanged),
            _                   => new AuthResult.Failed("other"),
        };
        var signin = SigninProviders.From(provider);

        probe.Funnel.SigninStarted(SigninMode.Browser, signin);
        DiscoverySigninOutcome.Settle(probe.Funnel, signin, result);
        DiscoverySigninOutcome.Settle(probe.Funnel, signin, result);

        var props = probe.Only("setup_signin_finished").Properties;
        await Assert.That($"{props["result"]}/{props["error_kind"]}/{props["has_workspace"]}").IsEqualTo(expected);
    }

    /// <summary>A sign-in WorkOS discovery already ended is not ended again by its caller.</summary>
    [Test]
    public async Task A_sign_in_already_finished_is_not_settled_again() {
        var probe = StartCapturing();

        probe.Funnel.SigninStarted(SigninMode.Browser, SigninProvider.WorkOS);
        probe.Funnel.SigninFinished(EventResult.Success, SigninProvider.WorkOS, null, hasWorkspace: false);
        DiscoverySigninOutcome.Settle(probe.Funnel, SigninProvider.WorkOS, new AuthResult.Failed("declined"));

        await Assert.That(probe.Captured("setup_signin_finished").Count).IsEqualTo(1);
    }

    [Test]
    public async Task Started_carries_its_entry_conditions() {
        var probe = StartCapturing();

        // Mixed, so a transposed mapping fails.
        probe.Funnel.Started(hasExistingProfile: true, serverUrlProvided: false, noPrompt: true);

        var props = probe.Events[0].Properties;
        await Assert.That(props["has_existing_profile"]!.GetValue<bool>()).IsTrue();
        await Assert.That(props["server_url_provided"]!.GetValue<bool>()).IsFalse();
        await Assert.That(props["no_prompt"]!.GetValue<bool>()).IsTrue();
    }

    /// <summary>Workspace creation's duration runs from the answer to create, and a failure before it has none.</summary>
    [Test]
    public async Task Workspace_duration_runs_from_the_answer_to_create() {
        var time  = new FakeTimeProvider();
        var probe = StartCapturing(time);

        probe.Funnel.WorkspaceFinished(EventResult.Error, WorkspaceErrorKind.InvalidName);
        probe.Funnel.WorkspaceAnswered(WorkspaceChoice.Create);
        time.Advance(TimeSpan.FromSeconds(40));
        probe.Funnel.WorkspaceFinished(EventResult.Success, null);

        var finished = probe.Captured("setup_workspace_finished");
        await Assert.That(finished[0].Properties.ContainsKey("duration_bucket")).IsFalse();
        await Assert.That(finished[0].Properties["error_kind"]!.GetValue<string>()).IsEqualTo("invalid_name");
        await Assert.That(finished[1].Properties["duration_bucket"]!.GetValue<string>()).IsEqualTo("30s_2m");
    }

    // The server's own events and kcap-web's cli_auth_return have other producers; sharing a name double-counts.
    [Test]
    public async Task No_funnel_event_collides_with_a_server_event_name() {
        string[] serverEvents = [
            "user_registered", "user_logged_in", "cli_setup_completed", "session_ingest_started",
            "session_ingest_ended", "eval_ran", "fact_retained", "daemon_connected",
            "daemon_disconnected", "hosted_agent_started", "hosted_agent_ended",
            "cli_auth_return",
        ];

        var setup = TelemetryCatalog.Current.Events.Select(e => e.Name).Where(n => n.StartsWith("setup_", StringComparison.Ordinal)).ToList();

        await Assert.That(setup.Count).IsEqualTo(12);
        await Assert.That(setup.Intersect(serverEvents)).IsEmpty();
    }

    /// <summary>A zero-tenant run with no provisioner dead-ends, yet sign-in itself worked: it finishes as a success
    /// with no workspace.</summary>
    [Test]
    public async Task WorkOSDiscovery_reports_a_zero_tenant_sign_in_as_a_success_without_a_workspace() {
        var probe = StartCapturing();
        probe.Funnel.SigninStarted(SigninMode.Browser, SigninProvider.WorkOS);

        var proxy = Substitute.For<IAuthProxyClient>();
        proxy.DiscoverWorkOSTenantsAsync(Arg.Any<string>(), Arg.Any<string>())
             .Returns(Task.FromResult(new Cli.Core.Auth.DiscoveryResult([], DiscoveryError.None)));

        var flow = await WorkOSDiscovery.DiscoverAsync(
            "https://auth.kcap.ai", new ProxyConfigResponse { WorkOSClientId = "client_d" },
            proxy, Substitute.For<ITenantPicker>(), probe.Telemetry.Funnel,
            ()     => Task.FromResult<WorkOSAuthResponse?>(new WorkOSAuthResponse { AccessToken = "acc", RefreshToken = "rt" }),
            (_, _) => Task.FromResult<WorkOSAuthResponse?>(null), TimeProvider.System);

        await Assert.That(flow).IsTypeOf<WorkOSDiscoveryFlow.NoTenants>();
        var finished = probe.Only("setup_signin_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo("success");
        await Assert.That(finished["provider"]!.GetValue<string>()).IsEqualTo("workos");
        await Assert.That(finished["has_workspace"]!.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task WorkOSDiscovery_reports_a_failed_sign_in() {
        var probe = StartCapturing();
        probe.Funnel.SigninStarted(SigninMode.Browser, SigninProvider.WorkOS);

        await WorkOSDiscovery.DiscoverAsync(
            "https://auth.kcap.ai", new ProxyConfigResponse { WorkOSClientId = "client_d" },
            Substitute.For<IAuthProxyClient>(), Substitute.For<ITenantPicker>(), probe.Telemetry.Funnel,
            ()     => Task.FromResult<WorkOSAuthResponse?>(null),
            (_, _) => Task.FromResult<WorkOSAuthResponse?>(null), TimeProvider.System);

        var finished = probe.Only("setup_signin_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo("error");
        await Assert.That(finished["error_kind"]!.GetValue<string>()).IsEqualTo("failed");
        await Assert.That(finished.ContainsKey("has_workspace")).IsFalse();
    }
}
