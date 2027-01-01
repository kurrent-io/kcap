using System.Text.RegularExpressions;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Harness.OpenCode;

namespace Capacitor.Cli.Tests.Unit.Harness.OpenCode;

/// <summary>A user-run OpenCode tells kcap's MCP servers nothing about the calling session, so the
/// plugin stamps it on the tools whose session_id names the caller, when the call names none.</summary>
public partial class OpenCodeSessionStampTests {
    const string Content = OpenCodeExtensionInstaller.ExtensionContent;

    [GeneratedRegex("""const CALLER_SESSION_TOOL = new RegExp\("(?<open>[^"]*)" \+ \[(?<list>[^\]]*)\]\.join\("\|"\) \+ "(?<close>[^"]*)"\)""")]
    private static partial Regex StampedToolLiteral();

    static readonly Match Literal = StampedToolLiteral().Match(Content);

    static IReadOnlyList<string> StampedTools() => [.. QuotedName().Matches(Literal.Groups["list"].Value).Select(m => m.Groups[1].Value)];

    /// <summary>The pattern the script builds; it uses nothing .NET reads differently.</summary>
    static readonly Regex Stamped = new(Literal.Groups["open"].Value + string.Join("|", StampedTools()) + Literal.Groups["close"].Value);

    static string Hook() => Content[Content.IndexOf("\"tool.execute.before\"", StringComparison.Ordinal)..];

    /// <summary>A tool that is no longer served would stamp nothing, silently.</summary>
    [Test]
    public async Task Every_stamped_tool_takes_a_session_id() {
        await Assert.That(StampedTools().Count).IsEqualTo(14);

        foreach (var name in StampedTools())
            await Assert.That(McpToolsetTools.ByToolset.Values.SelectMany(t => t).FirstOrDefault(t => t.Name == name)?.InputSchema.Properties.ContainsKey("session_id"))
                .IsTrue().Because(name);
    }

    [Test]
    [Arguments("kcap")]
    [Arguments("kcap-work")]
    [Arguments("kcap-workitems")]
    [Arguments("kcap_mine")]
    public async Task Exactly_those_tools_are_stamped_on_any_kcap_server(string server) {
        foreach (var tool in McpToolsetTools.ByToolset.Values.SelectMany(t => t).Select(t => t.Name)) {
            await Assert.That(Stamped.IsMatch($"{server}_{tool}")).IsEqualTo(StampedTools().Contains(tool)).Because(tool);
            await Assert.That(Stamped.IsMatch($"linear_{tool}")).IsFalse().Because(tool);
            await Assert.That(Stamped.IsMatch($"kcapfoo_{tool}")).IsFalse().Because(tool);
        }
    }

    /// <summary>On list_loose_ends session_id is a filter, so a default narrows "my loose ends" to this
    /// session; close_loose_end retries without a session only one it defaulted itself.</summary>
    [Test]
    [Arguments("list_loose_ends")]
    [Arguments("close_loose_end")]
    public async Task A_tool_whose_session_id_is_not_the_caller_is_never_stamped(string tool) =>
        await Assert.That(StampedTools()).DoesNotContain(tool);

    /// <summary>The stamp lands on the object OpenCode sends on, never a replacement it would not see; a
    /// session_id the call names wins; and only a session proven top-level is stamped, waiting for one
    /// still being classified rather than stamping what may be a subagent.</summary>
    [Test]
    public async Task The_stamp_mutates_the_args_only_for_a_missing_session_on_a_proven_top_level_session() {
        var hook = Hook();

        await Assert.That(hook).Contains("""if (args.session_id !== undefined && args.session_id !== null && args.session_id !== "") return""");
        await Assert.That(hook).Contains("const pending = pendingStart.get(sid)");
        await Assert.That(hook).Contains("if (!started.has(sid) || children.has(sid)) return");
        await Assert.That(hook).Contains("args.session_id = sid");
        await Assert.That(hook).DoesNotContain("output.args =");
        await Assert.That(hook).Contains("} catch {");
    }

    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex QuotedName();
}
