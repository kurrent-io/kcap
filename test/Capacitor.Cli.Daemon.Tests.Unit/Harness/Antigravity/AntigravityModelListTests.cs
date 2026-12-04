using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

/// <summary>The output shape is the one <c>agy models</c> 1.5.19 prints for a signed-in account.</summary>
public class AntigravityModelListTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static readonly AntigravityModelList List = new("/home/u", NullLogger.Instance);

    [Test]
    public async Task The_effort_variants_of_a_model_become_one_option() {
        var models = List.Parse(
            "gemini-4-neon-high\tGemini 4 Neon (High)\n"
          + "gemini-4-neon-xhigh\tGemini 4 Neon (XHigh)\n"
          + "gemini-4-neon-low\tGemini 4 Neon (Low)\n"
          + "claude-opus-5-5-medium\tClaude Opus 5.5 (Medium)\n");

        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("gemini-4-neon", "Gemini 4 Neon", ["low", "high", "xhigh"]),
            new VendorModelOption("claude-opus-5-5", "Claude Opus 5.5", ["medium"]),
        ])).IsTrue();
    }

    /// <summary>agy refuses <c>--effort</c> for a model it lists without variants. The columns are
    /// space-aligned here, the shape a terminal gets rather than a pipe.</summary>
    [Test]
    public async Task A_model_listed_without_variants_takes_no_effort() {
        var models = List.Parse(
            "gemini-4-neon-high             Gemini 4 Neon (High)\n"
          + "gemini-pro-orchestrator-argon  Orchestrator (Argon)\n");

        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("gemini-4-neon", "Gemini 4 Neon", ["high"]),
            new VendorModelOption("gemini-pro-orchestrator-argon", "Orchestrator (Argon)", []),
        ])).IsTrue();
    }

    /// <summary>With no variant anywhere in the list, nothing says which models take an effort.</summary>
    [Test]
    public async Task A_list_without_any_variant_says_nothing_about_effort() {
        await Assert.That(List.Parse("gemini-3.5-flash\tGemini 3.5 Flash\n")!.Single())
            .IsEqualTo(new VendorModelOption("gemini-3.5-flash", "Gemini 3.5 Flash"));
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

        await Assert.That(models!.Single().Value).IsEqualTo("gemini-4-neon");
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

    /// <summary>Under <c>AGY_ADC_AUTH</c> agy refuses to list models at all.</summary>
    [Test]
    public async Task The_command_runs_on_agys_own_sign_in() {
        var environment = new Dictionary<string, string?> { ["AGY_ADC_AUTH"] = "1", ["GOOGLE_CLOUD_PROJECT"] = "p" };

        List.PrepareEnvironment(environment, Tmp.PathTo("probe"));

        await Assert.That(environment.ContainsKey("AGY_ADC_AUTH")).IsFalse();
        await Assert.That(environment["GOOGLE_CLOUD_PROJECT"]).IsEqualTo("p");
    }

    /// <summary>A launch runs under a private home with no agy config, so a custom model from the operator's
    /// own settings would be listed yet unknown to it.</summary>
    [Test]
    public async Task The_command_runs_under_a_private_home_like_a_hosted_launch() {
        var environment = new Dictionary<string, string?> {
            ["HOME"] = "/home/u", ["GEMINI_CLI_HOME"] = "/home/u/.gemini", ["XDG_CONFIG_HOME"] = "/home/u/.config",
        };

        new AntigravityModelList("/home/u", NullLogger.Instance, macHost: false, windowsHost: false)
            .PrepareEnvironment(environment, Tmp.PathTo("probe"));

        await Assert.That(environment["HOME"]).IsEqualTo(Tmp.PathTo("probe", "home"));
        await Assert.That(Directory.Exists(environment["TMPDIR"])).IsTrue();
        await Assert.That(environment.ContainsKey("GEMINI_CLI_HOME")).IsFalse();
        await Assert.That(environment.ContainsKey("XDG_CONFIG_HOME")).IsFalse();
    }

    /// <summary>On a mac agy finds its sign-in through the login keychain under <c>HOME</c>, and the home
    /// persists between probes, so the link is made once.</summary>
    [Test]
    [RunOn(OS.Linux | OS.MacOs)]
    public async Task A_mac_probe_links_the_login_keychain_into_its_home_once() {
        var userHome = Tmp.CreateDir("user").Path;
        Tmp.CreateDir("user", "Library", "Keychains");
        var list = new AntigravityModelList(userHome, NullLogger.Instance, macHost: true, windowsHost: false);

        list.PrepareEnvironment(new Dictionary<string, string?>(), Tmp.PathTo("probe"));
        list.PrepareEnvironment(new Dictionary<string, string?>(), Tmp.PathTo("probe"));

        var link = new DirectoryInfo(Tmp.PathTo("probe", "home", "Library", "Keychains"));
        await Assert.That(link.LinkTarget).IsEqualTo(Path.Combine(userHome, "Library", "Keychains"));
    }

    [Test]
    public async Task No_operator_file_changes_the_list() {
        await Assert.That(List.FingerprintPaths).IsEmpty();
    }
}
