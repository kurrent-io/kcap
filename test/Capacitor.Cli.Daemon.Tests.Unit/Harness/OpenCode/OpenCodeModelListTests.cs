using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Daemon.Harness.OpenCode;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.OpenCode;

public class OpenCodeModelListTests {
    static readonly OpenCodePaths Paths = new(new UserHome("/home/u"), configDir: null, xdgConfigHome: null, xdgDataHome: null);
    static readonly OpenCodeModelList List = new(Paths, _ => null);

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
    public async Task The_probe_never_starts_the_background_service() {
        await Assert.That(List.Arguments.SequenceEqual(["models", "--standalone"])).IsTrue();
    }

    /// <summary>A hosted launch runs with external plugins off, so a plugin's provider must not be listed.</summary>
    [Test]
    public async Task The_command_runs_without_external_plugins_like_a_hosted_launch() {
        var environment = new Dictionary<string, string?>();

        List.PrepareEnvironment(environment);

        await Assert.That(environment[OpenCodeLaunchEnvironment.PureVariable]).IsEqualTo("1");
    }

    [Test]
    public async Task A_provider_sign_in_or_global_config_change_is_a_catalog_change() {
        await Assert.That(List.FingerprintPaths).Contains(Path.Combine(Paths.DataDir, "auth.json"));
        await Assert.That(List.FingerprintPaths).Contains(Path.Combine(Paths.GlobalConfigDir, "opencode.json"));
        await Assert.That(List.FingerprintPaths).Contains(Path.Combine("/home/u", ".opencode", "opencode.json"));
    }

    [Test]
    public async Task The_config_layers_the_daemon_environment_names_are_watched_too() {
        var list = new OpenCodeModelList(Paths, name => name switch {
            "OPENCODE_CONFIG"     => "/etc/opencode/team.json",
            "OPENCODE_CONFIG_DIR" => "/srv/opencode",
            _                     => null,
        });

        await Assert.That(list.FingerprintPaths).Contains("/etc/opencode/team.json");
        await Assert.That(list.FingerprintPaths).Contains(Path.Combine("/srv/opencode", "opencode.json"));
        await Assert.That(list.FingerprintPaths).Contains(Path.Combine(Paths.GlobalConfigDir, "opencode.json"));
    }
}
