
namespace Capacitor.Telemetry.Catalog.Tests.Unit;

public class CommandEventsTests {
    [Test]
    [Arguments("hook")]
    [Arguments("watch")]
    [Arguments("mcp")]
    [Arguments("permission-request")]
    [Arguments("generate-whats-done")]
    [Arguments("set-title")]
    [Arguments("copilot-finalize")]
    [Arguments("cursor-verify-appendonly")]
    [Arguments("refresh-token")]
    [Arguments("muse-assistant")]
    [Arguments("grok-bot")]
    [Arguments("ide")]
    [Arguments("vibe-subagents")]
    public async Task Machine_driven_verbs_are_not_reportable(string command) {
        await Assert.That(CommandEvents.IsReportable(command)).IsFalse();
    }

    [Test]
    [Arguments("setup")]
    [Arguments("recap")]
    [Arguments("daemon")]
    [Arguments("status")]
    [Arguments("import")]
    public async Task Human_verbs_are_reportable(string command) {
        await Assert.That(CommandEvents.IsReportable(command)).IsTrue();
    }

    // `uninstall` is human-invoked, unlike the rest of the denylist — it's excluded for a
    // different reason: Directory.Delete on the config dir happens BEFORE the ProcessExit
    // telemetry flush, and a failed POST spills to the telemetry spool via
    // TelemetrySpool.Append, which Directory.CreateDirectory's the config dir right back into
    // existence. Program.cs already skips the update check for the identical reason.
    [Test]
    public async Task Uninstall_is_not_reportable() {
        await Assert.That(CommandEvents.IsReportable("uninstall")).IsFalse();
    }

    [Test]
    public async Task Known_subcommands_are_reported() {
        await Assert.That(CommandEvents.Subcommand("daemon", ["daemon", "start"])).IsEqualTo("start");
        await Assert.That(CommandEvents.Subcommand("plugin", ["plugin", "install"])).IsEqualTo("install");
        await Assert.That(CommandEvents.Subcommand("plugin", ["plugin", "install-recording", "--grok"])).IsEqualTo("install-recording");
        await Assert.That(CommandEvents.Subcommand("plugin", ["plugin", "remove-recording", "--cursor"])).IsEqualTo("remove-recording");
        await Assert.That(CommandEvents.Subcommand("config", ["config", "set", "server_url", "https://acme.kcap.ai"])).IsEqualTo("set");
        await Assert.That(CommandEvents.Subcommand("curate", ["curate", "apply"])).IsEqualTo("apply");
    }

    [Test]
    public async Task Muse_assistant_is_a_known_verb() {
        await Assert.That(CommandEvents.ReportableCommand("muse-assistant")).IsEqualTo("muse-assistant");
    }

    [Test]
    public async Task Unknown_subcommand_token_is_dropped() {
        await Assert.That(CommandEvents.Subcommand("daemon", ["daemon", "frobnicate"])).IsNull();
    }

    // The whole point of the allowlist: verbs whose positional is user data.
    [Test]
    public async Task Session_ids_and_paths_in_positionals_never_survive() {
        await Assert.That(CommandEvents.Subcommand("recap", ["recap", "0b9c1f4e-2a77-4d19-9f0e-1c2d3e4f5a6b"])).IsNull();
        await Assert.That(CommandEvents.Subcommand("hide",  ["hide",  "0b9c1f4e-2a77-4d19-9f0e-1c2d3e4f5a6b"])).IsNull();
        await Assert.That(CommandEvents.Subcommand("ignore", ["ignore", Path.Combine("Users", "alexey", "secret")])).IsNull();
        await Assert.That(CommandEvents.Subcommand("remap", ["remap", "git@github.com:acme/private.git"])).IsNull();
    }

    [Test]
    public async Task Verbs_with_no_subcommands_report_none() {
        await Assert.That(CommandEvents.Subcommand("status", ["status"])).IsNull();
        await Assert.That(CommandEvents.Subcommand("setup",  ["setup"])).IsNull();
    }

    [Test]
    [Arguments("setup")]
    [Arguments("daemon")]
    [Arguments("status")]
    [Arguments("hook")] // known-but-denylisted verbs are still KNOWN verbs — the two lists are independent
    [Arguments("uninstall")]
    [Arguments("sessions")]
    [Arguments("local")]
    [Arguments("ide")]
    public async Task Known_verbs_report_themselves(string command) {
        await Assert.That(CommandEvents.ReportableCommand(command)).IsEqualTo(command);
    }

    // The allowlist half of the redaction guarantee: `Program.cs` falls through to
    // `Unknown command: {command}` for anything not in its dispatch switch, and args[0] is
    // arbitrary — a fat-fingered session GUID, an absolute path pasted a token early, a repo URL.
    // None of these are real verbs, so none may reach the `command` property verbatim.
    [Test]
    [Arguments("0b9c1f4e-2a77-4d19-9f0e-1c2d3e4f5a6b")]
    [Arguments("/Users/me/work/acme-private")]
    [Arguments("git@github.com:acme/private.git")]
    public async Task Unrecognised_tokens_report_unknown(string command) {
        await Assert.That(CommandEvents.ReportableCommand(command)).IsEqualTo("unknown");
    }
}
