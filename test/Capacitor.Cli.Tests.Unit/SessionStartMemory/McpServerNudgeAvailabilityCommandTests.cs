using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.OpenCode;

namespace Capacitor.Cli.Tests.Unit.SessionStartMemory;

/// <summary>A server is known by the command its entry runs, and by the entry's name only where the command does not show it.</summary>
public class McpServerNudgeAvailabilityCommandTests {
    [TempHome] public required TempHome Home { get; init; }

    HarnessRegistry Harnesses => TestHarnesses.Under(Home);

    bool PlansAreServedBy(string entries) {
        Home.CreateFile(Path.GetRelativePath(Home.Path, Harnesses.Of<CursorHarness>().Paths.UserMcpJson), "{\"mcpServers\":{" + entries + "}}");
        return McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Cursor, Harnesses, "plans");
    }

    [Test]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp","plans"]}  """)]
    [Arguments("""  "my-plans": {"command":"/opt/homebrew/bin/kcap","args":["mcp","plans"]}  """)]
    [Arguments("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets","workitems,plans"]}  """)]
    [Arguments("""  "mine": {"command":"C:\\kcap\\kcap.exe","args":["mcp","--server-url","https://kcap.test","--toolsets","memory, plans"]}  """)]
    [Arguments("""  "kcap-newer": {"command":"kcap","args":["mcp","--toolsets","plans,not_known_yet"]}  """)]
    [Arguments("""  "kcap-dev": {"command":"dotnet","args":["run","--","mcp","plans"]}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp","plans"],"enabled":false}, "other": {"command":"kcap","args":["mcp","--toolsets","plans"]}  """)]
    [Arguments("""  "Kcap-Plans": {"command":"node","args":["kcap.js","mcp","plans"]}  """)]
    public async Task An_enabled_server_running_the_toolset_makes_it_available(string entries) =>
        await Assert.That(PlansAreServedBy(entries)).IsTrue();

    [Test]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp","sessions"]}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp",7]}  """)]
    [Arguments("""  "kcap-work": {"command":"sh","args":["-c","exec kcap mcp plans"]}  """)]
    [Arguments("""  "kcap-plans": {"url":"https://kcap.test/mcp","enabled":false}  """)]
    [Arguments("""  "kcap-plans": "kcap mcp plans"  """)]
    [Arguments("""  "kcap-plans": {"command":7}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":"mcp plans"}  """)]
    [Arguments("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets","workitems,sessions"]}  """)]
    [Arguments("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets","workitems,plans"],"disabled":true}  """)]
    [Arguments("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets","plans","--read-only"]}  """)]
    [Arguments("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets","plans","--readonly"]}  """)]
    [Arguments("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets=plans"]}  """)]
    [Arguments("""  "linear": {"command":"linear","args":["mcp","plans"]}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp","plans","--read-only"]}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp","plans","--toolsets=plans"]}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap","args":["mcp","judge"]}  """)]
    [Arguments("""  "kcap-work": {"command":"uvx","args":["mcp","run","kcap-plans"]}  """)]
    [Arguments("""  "my-kcap-work": {"command":"node","args":["kcap.js","mcp","--toolsets","plans"]}  """)]
    public async Task Anything_else_does_not(string entries) => await Assert.That(PlansAreServedBy(entries)).IsFalse();

    [Test]
    [Arguments("""  "kcap-plans": {"command":"/opt/bin/start-kcap"}  """)]
    [Arguments("""  "KCAP-Plans": {"command":"sh","args":["-c","exec kcap mcp plans"]}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap mcp plans"}  """)]
    [Arguments("""  "kcap-plans": {"url":"https://kcap.test/mcp"}  """)]
    [Arguments("""  "kcap-plans": {"command":"kcap"}  """)]
    [Arguments("""  "kcap-plans": {"command":[]}  """)]
    [Arguments("""  "kcap-plans": {"command":"uvx","args":["mcp","run","kcap-plans"]}  """)]
    public async Task An_entry_that_does_not_show_its_server_goes_by_its_name(string entries) {
        await Assert.That(PlansAreServedBy(entries)).IsTrue();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Cursor, Harnesses, "sessions")).IsFalse();
    }

    [Test]
    [Arguments("""  "linear": {"command":"linear","command":"other"}  """)]
    [Arguments("""  "linear": {"env":{},"url":"a","url":"b"}  """)]
    [Arguments("""  "linear": {"command":7}  """)]
    [Arguments("""  "linear": {"command":"linear","args":"mcp"}  """)]
    [Arguments("""  "linear": {"command":"linear","args":["mcp",{"a":1}]}  """)]
    [Arguments("""  "linear": ["linear"]  """)]
    [Arguments("""  "linear": null  """)]
    [Arguments("""  "kcap-sessions": {"command":"kcap","command":"kcap"}  """)]
    public async Task A_malformed_entry_hides_only_itself(string malformed) {
        const string plans = """ "kcap-plans": {"command":"kcap","args":["mcp","plans"]} """;

        await Assert.That(PlansAreServedBy($"{malformed},{plans}")).IsTrue();
        await Assert.That(PlansAreServedBy($"{plans},{malformed}")).IsTrue();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Cursor, Harnesses, "sessions")).IsFalse();
    }

    [Test]
    public async Task An_unreadable_file_serves_nothing() =>
        await Assert.That(PlansAreServedBy(""" "kcap-plans": {"command":"kcap","args":["mcp","plans"]}, """ + "}")).IsFalse();

    /// <summary>A server with nothing but reads lacks what the reminders ask for only where the toolset has writes.</summary>
    [Test]
    public async Task A_read_only_server_still_has_the_toolsets_that_only_read() {
        await Assert.That(PlansAreServedBy("""  "kcap-work": {"command":"kcap","args":["mcp","--toolsets","plans,sessions","--read-only"]}  """)).IsFalse();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Cursor, Harnesses, "sessions")).IsTrue();
    }

    /// <summary>A config an older kcap wrote starts the pages tools by the command's old name.</summary>
    [Test]
    public async Task The_old_command_for_pages_counts() {
        await Assert.That(PlansAreServedBy("""  "kcap-artefacts": {"command":"kcap","args":["mcp","artefacts"]}  """)).IsFalse();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Cursor, Harnesses, "pages")).IsTrue();
    }

    [Test]
    public async Task OpenCode_keeps_the_arguments_in_the_command() {
        Home.CreateFile(Path.GetRelativePath(Home.Path, Harnesses.Of<OpenCodeHarness>().Paths.McpConfigJson),
            """{"mcp":{"work":{"type":"local","command":["kcap","mcp","--toolsets","plans,workitems"],"enabled":true}}}""");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.OpenCode, Harnesses, "plans")).IsTrue();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.OpenCode, Harnesses, "memory")).IsFalse();
    }

    [Test]
    [Arguments("args = [\"mcp\", \"--toolsets\", \"plans,review\"]", true)]
    [Arguments("args = [\"mcp\", \"plans\"]\nenabled = true", true)]
    [Arguments("args = [\"mcp\", \"plans\"]\nenabled = false", false)]
    [Arguments("args = [\"mcp\", \"review\"]", false)]
    [Arguments("args = [\"mcp\", 7]", false)]
    [Arguments("args = [\"-c\", \"exec kcap mcp plans\"]", false)]
    public async Task Codex_is_read_the_same_way(string rest, bool served) {
        var config = Home.CreateFile("config.toml", $"[mcp_servers.anything]\ncommand = \"kcap\"\n{rest}\n");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Codex, Harnesses, "plans", config)).IsEqualTo(served);
    }

    [Test]
    [Arguments("command = \"kcap-wrapper\"", true)]
    [Arguments("command = \"kcap-wrapper\"\nenabled = false", false)]
    [Arguments("command = \"kcap\"\nargs = [\"mcp\", \"review\"]", false)]
    [Arguments("url = \"https://kcap.test/mcp\"", false)]
    [Arguments("command = \"kcap\"\nargs = \"mcp plans\"", false)]
    public async Task Codex_falls_back_to_the_name_only_for_a_command(string entry, bool served) {
        var config = Home.CreateFile("config.toml", $"[mcp_servers.Kcap-Plans]\n{entry}\n");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Codex, Harnesses, "plans", config)).IsEqualTo(served);
    }
}
