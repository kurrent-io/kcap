using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness.Claude;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Claude;

/// <summary>Pins the parse half of the Claude command probe against the real
/// <c>--input-format stream-json</c> initialize response shape — commands live at
/// <c>.response.response.commands</c>, each <c>{name, description, argumentHint}</c> — so a future
/// stream-json change surfaces here rather than as a silently empty picker.</summary>
public class ClaudeCommandProbeTests {
    // The control_response line, preceded by the system/hook lines the probe skips.
    const string Stdout =
        "{\"type\":\"system\",\"subtype\":\"hook_started\"}\n" +
        "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"kcap-command-probe\"," +
        "\"response\":{\"commands\":[" +
        "{\"name\":\"compact\",\"description\":\"Compact the conversation\",\"argumentHint\":\"\",\"builtin\":true}," +
        "{\"name\":\"model\",\"description\":\"\",\"argumentHint\":\"[model]\",\"builtin\":true,\"aliases\":[\"m\",\"\",7]}," +
        "{\"name\":\"plugin:kcap:recap\",\"description\":\"Recap a session (user)\",\"argumentHint\":\"[id]\",\"aliases\":[]}" +
        "]}}}\n";

    [Test]
    public async Task ParseCommands_reads_name_description_and_argument_hint_from_the_control_response() {
        var commands = ClaudeCommandProbe.ParseCommands(Stdout);

        await Assert.That(commands.Count).IsEqualTo(3);
        await Assert.That(commands[0].Listed).IsEqualTo(new HostedAgentCommand("compact", "Compact the conversation", null, BuiltIn: true));
        // Blank description and blank argumentHint both collapse to null.
        await Assert.That(commands[1].Listed).IsEqualTo(new HostedAgentCommand("model", null, "[model]", BuiltIn: true));
        await Assert.That(commands[2].Listed.Name).IsEqualTo("plugin:kcap:recap");
    }

    [Test]
    public async Task ParseCommands_reads_whether_a_command_is_built_in_and_its_aliases() {
        var commands = ClaudeCommandProbe.ParseCommands(Stdout);

        await Assert.That(commands[0].BuiltIn).IsTrue();
        await Assert.That(commands[1].BuiltIn).IsTrue();
        await Assert.That(commands[2].BuiltIn).IsFalse();
        await Assert.That(commands[2].Listed.BuiltIn).IsFalse();
        await Assert.That(commands[1].Aliases).IsEquivalentTo(["m"]);
        await Assert.That(commands[1].Answers("m")).IsTrue();
        await Assert.That(commands[2].Aliases).IsEmpty();
    }

    /// <summary>A Claude that marks nothing as built in has not said that its commands are not.</summary>
    [Test]
    public async Task ParseCommands_leaves_built_in_unsaid_for_a_Claude_without_the_mark() {
        var commands = ClaudeCommandProbe.ParseCommands(Stdout.Replace(",\"builtin\":true", ""))!;

        await Assert.That(commands.Select(command => command.Listed.BuiltIn)).IsEquivalentTo(new bool?[] { null, null, null });
    }

    /// <summary>A hosted agent refuses a built-in that only its terminal takes, so it is not offered.</summary>
    [Test]
    public async Task A_picker_is_offered_only_what_a_message_can_run() {
        var offered = ClaudeCommand.TakenFromComposer(ClaudeCommandProbe.ParseCommands(Stdout)!);

        await Assert.That(offered.Select(command => command.Name)).IsEquivalentTo(["compact", "plugin:kcap:recap"]);
    }

    /// <summary>A Claude that exits without answering has not said it has no commands.</summary>
    [Test]
    [Arguments("{\"type\":\"system\",\"subtype\":\"init\"}\n")]
    [Arguments("not json\n\n")]
    [Arguments("")]
    public async Task ParseCommands_is_null_without_a_control_response(string stdout) {
        await Assert.That(ClaudeCommandProbe.ParseCommands(stdout)).IsNull();
    }

    [Test]
    public async Task ParseCommands_is_empty_for_a_Claude_that_answers_with_no_commands() {
        const string none = """{"type":"control_response","response":{"subtype":"success","request_id":"kcap-command-probe","response":{"commands":[]}}}""";

        await Assert.That(ClaudeCommandProbe.ParseCommands(none + "\n")).IsEmpty();
    }

    /// <summary>An account launch's picker lists the commands its own directory provides, not the
    /// daemon's.</summary>
    [Test]
    [NotInParallel]
    public async Task Probe_runs_under_the_agents_account_directory() {
        using var home = new TempHome();
        var inherited = home.CreateDir(".claude-work");
        var other     = home.CreateDir(".claude-other");
        using var env = EnvScope.Exclusive("CLAUDE_CONFIG_DIR", inherited);

        var custom  = ClaudeCommandProbe.BuildStartInfo("claude", home.Path, new ResolvedAccount(other, "acct-other", "Other"), home);
        var builtIn = ClaudeCommandProbe.BuildStartInfo("claude", home.Path, new ResolvedAccount(home.CreateDir(".claude"), null, ".claude"), home);
        var none    = ClaudeCommandProbe.BuildStartInfo("claude", home.Path, null, home);

        await Assert.That(custom.Environment["CLAUDE_CONFIG_DIR"]).IsEqualTo((string)other);
        await Assert.That(builtIn.Environment.ContainsKey("CLAUDE_CONFIG_DIR")).IsFalse();
        await Assert.That(none.Environment["CLAUDE_CONFIG_DIR"]).IsEqualTo((string)inherited);
        await Assert.That(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")).IsEqualTo((string)inherited);
    }
}
