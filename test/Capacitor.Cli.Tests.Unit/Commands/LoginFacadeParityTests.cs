using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Auth;
using static Capacitor.Tests.Helpers.AuthFixtures;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// `LoginCommand`'s parity with the pre-re-plumb `HandleDiscoverLoginAsync`/
/// `OAuthLoginFlow.LoginWithDiscoveryAsync`: same exit codes, same final banner line, same
/// per-tenant token/profile publication, and no funnel events of the login path's own.
/// </summary>
public class LoginFacadeParityTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    string TokensDir  => Config.PathTo("tokens");
    string ConfigPath => AppConfig.GetConfigPath(Config.Root);

    ProfileConfig ReadConfig() => ConfigMutator.LoadPure(ConfigPath);

    bool TokenFileExists(string profile) => File.Exists(Path.Combine(TokensDir, $"{profile}.json"));

    // ── discover: GitHub, multiple tenants ──────────────────────────────────

    [Test]
    public async Task Discover_github_two_tenants_publishes_both_and_prints_todays_final_line() {
        using var handler = AuthHttp.Script(
            proxyConfig: """{"github_client_id":"cid"}""",
            tenants: TwoGitHubTenants);

        var progress = new RecordingAuthProgress();
        var facade   = NewFacade(Config.Root, progress, handler, PickerReturningFirst());

        var exit = await LoginCommand.HandleAsync(["login", "--discover", "--github", "--device"], null, ProfileConfig.DefaultName, facade, progress, NoTelemetry.Funnel);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(TokenFileExists("acme")).IsTrue();
        await Assert.That(TokenFileExists("contoso")).IsTrue();

        var cfg = ReadConfig();
        await Assert.That(cfg.ActiveProfile).IsEqualTo("acme");
        await Assert.That(cfg.Profiles["contoso"].ServerUrl).IsEqualTo("https://contoso.kcap.ai");

        // Pinned parity with the pre-re-plumb HandleDiscoverLoginAsync's final line (today's L913).
        await Assert.That(progress.Notices).Contains("Logged in. Active profile: acme.");
    }

    [Test]
    public async Task Discover_github_reports_sign_in_started_then_finished() {
        var probe = TelemetryProbe.Live("login", Config.Root);

        using var handler = AuthHttp.Script(
            proxyConfig: """{"github_client_id":"cid"}""",
            tenants: TwoGitHubTenants);

        var progress = new RecordingAuthProgress();
        var facade   = NewFacade(
            Config.Root, progress, handler, PickerReturningFirst(), telemetry: probe.Telemetry);

        var exit = await LoginCommand.HandleAsync(["login", "--discover", "--github", "--device"], null, ProfileConfig.DefaultName, facade, progress, probe.Funnel);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(probe.Names).IsEquivalentTo(
            ["setup_signin_started", "setup_signin_finished"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(probe.Only("setup_signin_started").Properties["mode"]!.GetValue<string>()).IsEqualTo("device");
        var finished = probe.Only("setup_signin_finished").Properties;
        await Assert.That(finished["result"]!.GetValue<string>()).IsEqualTo("success");
        await Assert.That(finished["provider"]!.GetValue<string>()).IsEqualTo("github");
        await Assert.That(finished["has_workspace"]!.GetValue<bool>()).IsTrue();
    }

    // ── login: known server ──────────────────────────────────────────────────

    /// <summary>`kcap login` to a known server reports the server's own sign-in.</summary>
    [Test]
    public async Task Login_known_server_reports_its_sign_in() {
        var probe = TelemetryProbe.Live("login", Config.Root);
        using var handler = AuthHttp.Script(authConfig: """{"provider":"GitHubApp","github_client_id":"cid"}""");
        var progress = new RecordingAuthProgress();
        var facade   = NewFacade(Config.Root, progress, handler, telemetry: probe.Telemetry);

        await LoginCommand.HandleAsync(["login", "--device"], "https://acme.kcap.ai", "acme", facade, progress, probe.Funnel);

        await Assert.That(probe.Names).IsEquivalentTo(
            ["setup_signin_started", "setup_signin_finished"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(probe.Only("setup_signin_finished").Properties["result"]!.GetValue<string>()).IsEqualTo("success");
    }

    [Test]
    public async Task Login_known_server_none_provider_exits_zero_and_writes_the_stamp() {
        using var handler  = AuthHttp.Script(authConfig: """{"provider":"None"}""");
        var       progress = new RecordingAuthProgress();
        var       facade   = NewFacade(Config.Root, progress, handler);

        await ConfigMutator.MutateAsync(Config.Root, c => c with {
            Profiles = new Dictionary<string, Profile> { ["solo"] = new() { ServerUrl = "https://none.example" } },
            ActiveProfile = "solo",
        });

        var exit = await LoginCommand.HandleAsync(["login"], "https://none.example", "solo", facade, progress, NoTelemetry.Funnel);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(progress.Notices).Contains("Server has no authentication configured — login not required.");
        await Assert.That(ReadConfig().Profiles["solo"].AuthProvider!.Provider).IsEqualTo(AuthProvider.None);
    }

    [Test]
    public async Task Login_known_server_failure_exits_one_without_a_second_message() {
        using var handler  = AuthHttp.Script(authConfig: """{"provider":"martian"}""");
        var       progress = new RecordingAuthProgress();
        var       facade   = NewFacade(Config.Root, progress, handler);

        var exit = await LoginCommand.HandleAsync(["login"], "https://acme.kcap.ai", ProfileConfig.DefaultName, facade, progress, NoTelemetry.Funnel);

        await Assert.That(exit).IsEqualTo(1);
        // Rendered once, by the facade itself — the adapter does not re-print AuthResult.Failed.Message.
        await Assert.That(progress.Errors).Count().IsEqualTo(1);
    }

    // A foreign profile writes no config, so a failed token save leaves nothing behind — `kcap login`
    // must not exit 0 having saved nothing.
    [Test]
    public async Task Login_known_server_token_only_commit_that_saves_nothing_exits_one() {
        await ConfigMutator.MutateAsync(Config.Root, c => c with {
            Profiles      = new Dictionary<string, Profile> { ["acme"] = new() { ServerUrl = "https://other.example" } },
            ActiveProfile = "acme",
        });
        Directory.CreateDirectory(Path.GetDirectoryName(TokensDir)!);
        await File.WriteAllTextAsync(TokensDir, "not a directory");

        try {
            using var handler  = AuthHttp.Script(authConfig: """{"provider":"GitHubApp","github_client_id":"cid"}""");
            var       progress = new RecordingAuthProgress();
            var       facade   = NewFacade(Config.Root, progress, handler);

            var exit = await LoginCommand.HandleAsync(["login", "--device"], "https://acme.kcap.ai", "acme", facade, progress, NoTelemetry.Funnel);

            await Assert.That(exit).IsEqualTo(1);
            await Assert.That(progress.Notices.Any(n => n.StartsWith("Logged in as", StringComparison.Ordinal))).IsFalse();
        } finally {
            File.Delete(TokensDir);
        }
    }

    // ── discover result mapping (pure) ──────────────────────────────────────

    [Test]
    public async Task MapDiscoverResult_github_committed_prints_the_active_profile_line() {
        var progress = new RecordingAuthProgress();
        var result   = new AuthResult.Committed("acme", "https://acme.kcap.ai", AuthProvider.GitHubApp, "alice", []);

        var exit = LoginCommand.MapDiscoverResult(result, progress);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(progress.Notices).Contains("Logged in. Active profile: acme.");
    }

    [Test]
    public async Task MapDiscoverResult_workos_committed_does_not_duplicate_the_facades_own_notice() {
        var progress = new RecordingAuthProgress();
        var result   = new AuthResult.Committed("eventuous", "https://eventuous.kcap.ai", AuthProvider.WorkOS, "Ada", []);

        var exit = LoginCommand.MapDiscoverResult(result, progress);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(progress.Notices).IsEmpty();
    }

    [Test]
    public async Task MapDiscoverResult_committed_without_a_saved_credential_fails() {
        var progress = new RecordingAuthProgress();
        var result   = new AuthResult.Committed("acme", "https://acme.kcap.ai", AuthProvider.GitHubApp, "alice", [], CredentialSaved: false);

        var exit = LoginCommand.MapDiscoverResult(result, progress);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(progress.Notices).IsEmpty();
    }

    [Test]
    public async Task MapDiscoverResult_retarget_prints_todays_setup_hint_and_fails() {
        var progress = new RecordingAuthProgress();
        var result   = new AuthResult.Retarget("kurrent");

        var exit = LoginCommand.MapDiscoverResult(result, progress);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(progress.Errors).Contains("Run `kcap setup kurrent` to configure that workspace.");
    }

    [Test]
    public async Task MapDiscoverResult_failed_exits_one_without_touching_progress() {
        var progress = new RecordingAuthProgress();
        var result   = new AuthResult.Failed("boom");

        var exit = LoginCommand.MapDiscoverResult(result, progress);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(progress.Notices).IsEmpty();
        await Assert.That(progress.Errors).IsEmpty();
    }

    [Test]
    public async Task MapDiscoverResult_cancelled_exits_one_without_touching_progress() {
        var progress = new RecordingAuthProgress();

        var exit = LoginCommand.MapDiscoverResult(new AuthResult.Cancelled(), progress);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(progress.Notices).IsEmpty();
        await Assert.That(progress.Errors).IsEmpty();
    }
}
