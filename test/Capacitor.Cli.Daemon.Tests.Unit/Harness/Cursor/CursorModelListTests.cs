using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Daemon.Harness.Cursor;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Cursor;

/// <summary>The output shape is the one <c>cursor-agent</c>'s <c>models</c> command formats, colours
/// already stripped by the probe.</summary>
public class CursorModelListTests {
    static readonly CursorPaths Paths = new(new UserHome("/home/u"));
    static readonly CursorModelList List = new(Paths, _ => null);

    [Test]
    public async Task Each_listed_model_becomes_an_option_with_its_name() {
        var models = List.Parse("""
            Available models

            auto - Auto (current, default)
            composer-2.5 - Composer 2.5
            claude-opus-5 - Claude Opus 5 (current)
            gpt-6 - GPT-6 (default)

            Tip: use --model <id> (or /model <id> in interactive mode) to switch.
            """);

        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("auto", "Auto"),
            new VendorModelOption("composer-2.5", "Composer 2.5"),
            new VendorModelOption("claude-opus-5", "Claude Opus 5"),
            new VendorModelOption("gpt-6", "GPT-6"),
        ])).IsTrue();
    }

    [Test]
    public async Task A_model_without_a_name_is_labelled_by_its_id() {
        var models = List.Parse("Available models\n\nsonnet-4.5\n");

        await Assert.That(models!.Single()).IsEqualTo(new VendorModelOption("sonnet-4.5", "sonnet-4.5"));
    }

    [Test]
    public async Task Windows_line_endings_parse_alike() {
        var models = List.Parse("Available models\r\n\r\ncomposer-2.5 - Composer 2.5\r\n");

        await Assert.That(models!.Single()).IsEqualTo(new VendorModelOption("composer-2.5", "Composer 2.5"));
    }

    [Test]
    [Arguments("Error: Authentication required. Run 'agent login', pass --api-key/--auth-token, or set CURSOR_API_KEY/CURSOR_AUTH_TOKEN.")]
    [Arguments("Available models\n\nTip: use --model <id> to switch.")]
    [Arguments("")]
    public async Task Output_without_a_model_is_no_list(string stdout) {
        await Assert.That(List.Parse(stdout)).IsNull();
    }

    /// <summary>An answer, not a failure: it withdraws the models an earlier account was offered, where a
    /// null would leave them advertised.</summary>
    [Test]
    public async Task An_account_with_no_models_is_an_empty_list() {
        await Assert.That(List.Parse("No models available for this account.\n")).IsEmpty();
    }

    [Test]
    public async Task A_sign_in_change_is_a_catalog_change() {
        await Assert.That(List.FingerprintPaths.Single()).IsEqualTo(Path.Combine(Paths.CursorDir, "cli-config.json"));
    }

    [Test]
    public async Task An_explicit_config_dir_holds_the_config_file() {
        var list = new CursorModelList(Paths, n => n == "CURSOR_CONFIG_DIR" ? "/etc/cursor-config" : null);

        await Assert.That(list.FingerprintPaths.Single()).IsEqualTo(Path.Combine("/etc/cursor-config", "cli-config.json"));
    }

    [Test]
    public async Task An_xdg_config_home_holds_the_config_file_under_cursor() {
        var list = new CursorModelList(Paths, n => n == "XDG_CONFIG_HOME" ? "/home/u/.xdg" : null);

        await Assert.That(list.FingerprintPaths.Single()).IsEqualTo(Path.Combine("/home/u/.xdg", "cursor", "cli-config.json"));
    }

    [Test]
    public async Task An_explicit_config_dir_outranks_xdg() {
        var list = new CursorModelList(Paths, n => n switch {
            "CURSOR_CONFIG_DIR" => "/etc/cursor-config",
            "XDG_CONFIG_HOME"   => "/home/u/.xdg",
            _                   => null,
        });

        await Assert.That(list.FingerprintPaths.Single()).IsEqualTo(Path.Combine("/etc/cursor-config", "cli-config.json"));
    }
}
