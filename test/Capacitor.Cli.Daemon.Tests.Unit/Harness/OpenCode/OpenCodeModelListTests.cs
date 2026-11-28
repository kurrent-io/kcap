using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Daemon.Harness.OpenCode;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.OpenCode;

public class OpenCodeModelListTests {
    static readonly OpenCodePaths Paths = new(new UserHome("/home/u"), configDir: null, xdgConfigHome: null, xdgDataHome: null);
    static readonly OpenCodeModelList List = new(Paths);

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

    [Test]
    public async Task A_provider_sign_in_or_config_change_is_a_catalog_change() {
        await Assert.That(List.FingerprintPaths).Contains(Path.Combine(Paths.DataDir, "auth.json"));
        await Assert.That(List.FingerprintPaths).Contains(Path.Combine(Paths.ConfigDir, "opencode.json"));
    }
}
