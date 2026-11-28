using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Antigravity;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

/// <summary>The output shape is the one <c>agy models</c> 1.5.19 prints for a signed-in account.</summary>
public class AntigravityModelListTests {
    static readonly AntigravityPaths Paths = new(new UserHome("/home/u"), geminiCliHome: null);
    static readonly AntigravityModelList List = new(Paths);

    [Test]
    public async Task Each_id_and_label_line_becomes_an_option() {
        var models = List.Parse(
            "gemini-4-neon-high\tGemini 4 Neon (High)\n"
          + "claude-opus-5-5-high\tClaude Opus 5.5 (High)\n"
          + "gpt-oss-120b-medium\tGPT-OSS 120B (Medium)\n");

        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("gemini-4-neon-high", "Gemini 4 Neon (High)"),
            new VendorModelOption("claude-opus-5-5-high", "Claude Opus 5.5 (High)"),
            new VendorModelOption("gpt-oss-120b-medium", "GPT-OSS 120B (Medium)"),
        ])).IsTrue();
    }

    /// <summary>The terminal shape: columns aligned with spaces rather than a TAB.</summary>
    [Test]
    public async Task Space_aligned_columns_parse_alike() {
        var models = List.Parse(
            "gemini-4-neon-high             Gemini 4 Neon (High)\n"
          + "gemini-pro-orchestrator-argon  Orchestrator (Argon)\n");

        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("gemini-4-neon-high", "Gemini 4 Neon (High)"),
            new VendorModelOption("gemini-pro-orchestrator-argon", "Orchestrator (Argon)"),
        ])).IsTrue();
    }

    [Test]
    [Arguments("\tAuto\n")]
    [Arguments("   Auto\n")]
    public async Task A_row_with_no_id_is_not_a_model(string stdout) {
        await Assert.That(List.Parse(stdout)).IsNull();
    }

    [Test]
    public async Task Progress_and_error_text_is_not_a_model() {
        var models = List.Parse("Fetching available models...\r\ngemini-4-neon-high\tGemini 4 Neon (High)\r\n");

        await Assert.That(models!.Single().Value).IsEqualTo("gemini-4-neon-high");
    }

    [Test]
    public async Task A_line_without_a_label_is_labelled_by_its_id() {
        await Assert.That(List.Parse("gemini-3.8-flash-low\n")!.Single())
            .IsEqualTo(new VendorModelOption("gemini-3.8-flash-low", "gemini-3.8-flash-low"));
    }

    [Test]
    public async Task Output_without_a_model_is_no_list() {
        await Assert.That(List.Parse("Error: Please sign in to view available models. Launch the CLI without arguments to sign in.\n")).IsNull();
    }

    /// <summary>Under <c>AGY_ADC_AUTH=1</c>, the daemon's own setting for hosted launches, agy refuses to
    /// list models at all.</summary>
    [Test]
    public async Task The_command_runs_on_the_account_sign_in() {
        var environment = new Dictionary<string, string?> { ["AGY_ADC_AUTH"] = "1", ["GOOGLE_CLOUD_PROJECT"] = "p" };

        List.PrepareEnvironment(environment);

        await Assert.That(environment.ContainsKey("AGY_ADC_AUTH")).IsFalse();
        await Assert.That(environment["GOOGLE_CLOUD_PROJECT"]).IsEqualTo("p");
    }

    [Test]
    public async Task A_settings_change_is_a_catalog_change() {
        await Assert.That(List.FingerprintPaths.Single()).IsEqualTo(Paths.CliSettingsJson);
    }
}
