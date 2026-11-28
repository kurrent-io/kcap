using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Daemon.Harness.OpenCode;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.OpenCode;

public class OpenCodeModelListTests {
    static readonly OpenCodePaths Paths = new(new UserHome("/home/u"), configDir: null, xdgConfigHome: null, xdgDataHome: null);
    static readonly OpenCodeModelList List = new(Paths, _ => null, _ => "2.4.1");

    [Test]
    public async Task Each_provider_model_line_becomes_an_option() {
        var models = List.Parse("""
            github-copilot/claude-opus-5.5
            opencode/big-pickle
            anthropic/claude-sonnet-5
            """);

        await Assert.That(models!.Select(m => m.Value).SequenceEqual(
            ["github-copilot/claude-opus-5.5", "opencode/big-pickle", "anthropic/claude-sonnet-5"])).IsTrue();
        await Assert.That(models!.All(m => m.Label == m.Value)).IsTrue();
    }

    [Test]
    public async Task Lines_that_are_not_model_ids_are_skipped() {
        var models = List.Parse("Warning: config has unknown keys\nopencode/big-pickle\n\nINFO starting server\n");

        await Assert.That(models!.Single().Value).IsEqualTo("opencode/big-pickle");
    }

    [Test]
    public async Task A_repeated_id_is_listed_once() {
        var models = List.Parse("opencode/big-pickle\nopencode/big-pickle\n");

        await Assert.That(models!.Single().Value).IsEqualTo("opencode/big-pickle");
    }

    [Test]
    public async Task Output_without_a_model_is_no_list() {
        await Assert.That(List.Parse("Error: no providers configured\n")).IsNull();
    }

    [Test]
    [Arguments("2.4.1")]
    [Arguments("2.0.0")]
    public async Task A_2x_cli_answers_without_starting_the_background_service(string version) {
        var list = new OpenCodeModelList(Paths, _ => null, _ => version);

        await Assert.That(list.ArgumentsFor("/opt/opencode").SequenceEqual(["models", "--standalone"])).IsTrue();
    }

    /// <summary>1.x has no background service and rejects <c>--standalone</c> as an unknown argument.</summary>
    [Test]
    public async Task A_1x_cli_is_asked_without_the_flag_it_does_not_know() {
        var list = new OpenCodeModelList(Paths, _ => null, _ => "1.18.31");

        await Assert.That(list.ArgumentsFor("/opt/opencode").SequenceEqual(["models"])).IsTrue();
    }

    [Test]
    public async Task An_unknown_build_is_asked_as_a_current_one() {
        var list = new OpenCodeModelList(Paths, _ => null, _ => null);

        await Assert.That(list.ArgumentsFor("/opt/opencode").SequenceEqual(["models", "--standalone"])).IsTrue();
    }

    [Test]
    public async Task The_version_is_read_from_the_cli_the_probe_runs() {
        string? asked = null;
        var list = new OpenCodeModelList(Paths, _ => null, path => { asked = path; return "2.4.1"; });

        list.ArgumentsFor("/opt/opencode");

        await Assert.That(asked).IsEqualTo("/opt/opencode");
    }

    /// <summary>A hosted launch runs with external plugins off, and a plugin can add a provider; and the
    /// probe directory may sit inside a checkout whose project config must not reach the machine's list.</summary>
    [Test]
    public async Task The_command_runs_without_plugins_or_project_config() {
        var environment = new Dictionary<string, string?>();

        List.PrepareEnvironment(environment, "/probe");

        await Assert.That(environment[OpenCodeLaunchEnvironment.PureVariable]).IsEqualTo("1");
        await Assert.That(environment[OpenCodeLaunchEnvironment.ProjectConfigVariable]).IsEqualTo("1");
    }

    [Test]
    public async Task A_provider_sign_in_or_global_config_change_is_a_catalog_change() {
        await Assert.That(List.FingerprintPaths).Contains(Path.Combine(Paths.DataDir, "auth.json"));
        await Assert.That(List.FingerprintPaths).Contains(Path.GetFullPath(Path.Combine(Paths.GlobalConfigDir, "opencode.json")));
        await Assert.That(List.FingerprintPaths).Contains(Path.GetFullPath(Path.Combine("/home/u", ".opencode", "opencode.json")));
    }

    /// <summary>The probe runs in a directory of its own, so a relative layer must name the file the
    /// fingerprint watches, which the daemon resolves against its own working directory.</summary>
    [Test]
    public async Task A_relative_config_layer_is_watched_and_handed_to_the_probe_as_one_absolute_path() {
        var list        = new OpenCodeModelList(Paths, name => name == "OPENCODE_CONFIG" ? Path.Combine("team", "opencode.json") : null, _ => "2.4.1");
        var environment = new Dictionary<string, string?> { ["OPENCODE_CONFIG"] = Path.Combine("team", "opencode.json") };
        var absolute    = Path.GetFullPath(Path.Combine("team", "opencode.json"));

        list.PrepareEnvironment(environment, "/probe");

        await Assert.That(list.FingerprintPaths).Contains(absolute);
        await Assert.That(environment["OPENCODE_CONFIG"]).IsEqualTo(absolute);
    }

    [Test]
    public async Task The_config_layers_the_daemon_environment_names_are_watched_too() {
        var list = new OpenCodeModelList(Paths, name => name switch {
            "OPENCODE_CONFIG"     => "/etc/opencode/team.json",
            "OPENCODE_CONFIG_DIR" => "/srv/opencode",
            _                     => null,
        }, _ => "2.4.1");

        await Assert.That(list.FingerprintPaths).Contains(Path.GetFullPath("/etc/opencode/team.json"));
        await Assert.That(list.FingerprintPaths).Contains(Path.GetFullPath(Path.Combine("/srv/opencode", "opencode.json")));
        await Assert.That(list.FingerprintPaths).Contains(Path.GetFullPath(Path.Combine(Paths.GlobalConfigDir, "opencode.json")));
    }
}
