using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class McpToolsetOptionsTests {
    static string[] Split(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    static async Task<McpToolsetOptions> Accepted(params string[] args) {
        var parsed = McpToolsetOptions.Parse(args, out var refusal);

        await Assert.That(refusal).IsNull();
        return parsed!;
    }

    [Test]
    public async Task Toolsets_alone_set_nothing_else() {
        var parsed = await Accepted("--toolsets", "plans");

        await Assert.That(parsed.Toolsets).IsEquivalentTo(["plans"]);
        await Assert.That(parsed.ReadOnly).IsFalse();
        await Assert.That(parsed.Pr).IsNull();
        await Assert.That(parsed.Driver).IsNull();
        await Assert.That(parsed.Warning).IsNull();
    }

    [Test]
    public async Task Options_are_read_in_any_order() {
        var parsed = await Accepted(Split("--pr 7 --driver cursor --toolsets review,flows --owner acme --read-only --repo widget"));

        await Assert.That(parsed.Toolsets).IsEquivalentTo(["review", "flows"]);
        await Assert.That(parsed.ReadOnly).IsTrue();
        await Assert.That(parsed.Pr).IsEqualTo(new PrIdentity("acme", "widget", 7));
        await Assert.That(parsed.Driver).IsEqualTo("cursor");
    }

    [Test]
    public async Task Every_toolset_is_accepted_and_spaces_in_a_quoted_list_are_ignored() =>
        await Assert.That((await Accepted("--toolsets", string.Join(", ", KcapMcpToolsets.Names))).Toolsets).IsEquivalentTo(KcapMcpToolsets.Names);

    /// <summary>A config can be newer than the kcap it starts.</summary>
    [Test]
    [Arguments("plans,nope", "`nope` is not a toolset")]
    [Arguments("nope,plans,Review", "`nope`, `Review` are not toolsets")]
    public async Task An_unknown_toolset_is_left_out_with_a_warning_naming_the_known_ones(string toolsets, string warning) {
        var parsed = await Accepted("--toolsets", toolsets);

        await Assert.That(parsed.Toolsets).IsEquivalentTo(["plans"]);
        await Assert.That(parsed.Warning!).Contains(warning);
        foreach (var name in KcapMcpToolsets.Names) await Assert.That(parsed.Warning).Contains(name);
    }

    /// <summary>Program.cs reads these on every command.</summary>
    [Test]
    public async Task Options_every_command_takes_are_let_through() =>
        await Assert.That((await Accepted(Split("--server-url https://kcap.test --no-update-check --toolsets plans"))).Toolsets).IsEquivalentTo(["plans"]);

    [Test]
    [Arguments("--read-only", "--toolsets is required")]
    [Arguments("--toolsets", "--toolsets needs a value")]
    [Arguments("--toolsets --read-only", "--toolsets needs a value")]
    [Arguments("--toolsets ,", "empty")]
    [Arguments("--toolsets plans,,review", "empty")]
    [Arguments("--toolsets plans,", "empty")]
    [Arguments("--toolsets plans,plans", "`plans` twice")]
    [Arguments("--toolsets nope", "`nope` is not a toolset")]
    [Arguments("--toolsets judge,Plans", "`judge`, `Plans` are not toolsets")]
    [Arguments("--toolsets plans,nope,nope", "`nope` twice")]
    [Arguments("--toolsets plans,nope --readonly", "`--readonly`")]
    [Arguments("--toolsets plans, review", "`review`")]
    [Arguments("--toolsets=plans", "`--toolsets=plans`")]
    [Arguments("--toolset plans", "`--toolset`")]
    [Arguments("--toolsets plans --read-only=true", "`--read-only=true`")]
    [Arguments("--toolsets plans --readonly", "`--readonly`")]
    [Arguments("--toolsets plans --Read-Only", "`--Read-Only`")]
    [Arguments("--toolsets plans --read-only true", "`true`")]
    [Arguments("--toolsets plans --read-only --read-only", "--read-only is given twice")]
    [Arguments("--toolsets plans --toolsets review", "--toolsets is given twice")]
    [Arguments("--toolsets plans pages", "`pages`")]
    [Arguments("--toolsets review --owner acme", "--owner, --repo and --pr go together")]
    [Arguments("--toolsets review --owner acme --repo widget", "--owner, --repo and --pr go together")]
    [Arguments("--toolsets review --repo widget --pr 7", "--owner, --repo and --pr go together")]
    [Arguments("--toolsets review --owner --repo widget --pr 7", "--owner needs a value")]
    [Arguments("--toolsets review --owner acme --repo widget --pr", "--pr needs a value")]
    [Arguments("--toolsets review --owner acme --repo widget --pr seven", "`seven`")]
    [Arguments("--toolsets review --owner acme --repo widget --pr 0", "`0`")]
    [Arguments("--toolsets plans --owner acme --repo widget --pr 7", "review")]
    [Arguments("--toolsets plans --pr 7", "review")]
    [Arguments("--toolsets plans --driver cursor", "flows")]
    [Arguments("--toolsets flows --driver", "--driver needs a value")]
    [Arguments("--toolsets plans --server-url", "--server-url needs a value")]
    public async Task Anything_else_is_refused_by_name_with_what_is_accepted(string line, string culprit) {
        var parsed = McpToolsetOptions.Parse(Split(line), out var refusal);

        await Assert.That(parsed).IsNull();
        await Assert.That(refusal!).StartsWith("kcap mcp: ");
        await Assert.That(refusal![..refusal.IndexOf("Usage:", StringComparison.Ordinal)]).Contains(culprit);
        await Assert.That(refusal).Contains("--toolsets <names>");
        foreach (var name in KcapMcpToolsets.Names) await Assert.That(refusal[refusal.IndexOf("Usage:", StringComparison.Ordinal)..]).Contains(name);
    }
}
