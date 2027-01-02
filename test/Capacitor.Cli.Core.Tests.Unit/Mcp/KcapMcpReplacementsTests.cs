using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

public class KcapMcpReplacementsTests {
    static string ToolsetOf(string oldName) => oldName["kcap-".Length..] is "artefacts" ? "pages" : oldName["kcap-".Length..];

    [Test]
    public async Task Every_toolset_kept_its_server_name_or_is_on_the_server_that_replaced_it() {
        foreach (var toolset in KcapMcpToolsets.Names) {
            var name   = $"kcap-{toolset}";
            var server = KcapMcpServers.All.Single(s => s.Toolsets.Contains(toolset)).Name;

            await Assert.That(KcapMcpReplacements.ByOldName.GetValueOrDefault(name, name)).IsEqualTo(server);
        }
    }

    [Test]
    public async Task A_replaced_name_is_no_name_of_a_server_and_is_found_in_any_casing() {
        await Assert.That(KcapMcpReplacements.ByOldName.Keys.Intersect(KcapMcpServers.All.Select(s => s.Name))).IsEmpty();
        await Assert.That(KcapMcpReplacements.ByOldName["KCAP-Review"]).IsEqualTo("kcap-work");
    }

    [Test]
    public async Task An_old_registration_is_what_kcap_wrote_for_that_name() {
        foreach (var name in KcapMcpToolsets.Names.Select(t => $"kcap-{t}").Append("kcap-artefacts")) {
            var old = KcapMcpReplacements.OldRegistration(name)!;

            await Assert.That(old.Args).IsEquivalentTo(["mcp", name["kcap-".Length..]]);
            await Assert.That(old.ToolTimeout is not null).IsEqualTo(ToolsetOf(name) is "flows" or "pass").Because(name);
        }

        await Assert.That(KcapMcpReplacements.OldRegistration("kcap-flows", "grok")!.Args).IsEquivalentTo(["mcp", "flows", "--driver", "grok"]);
        await Assert.That(KcapMcpReplacements.OldRegistration("kcap-plans", "grok")!.Args).IsEquivalentTo(["mcp", "plans"]);
        await Assert.That(KcapMcpReplacements.OldRegistration("kcap-work")).IsNull();
        await Assert.That(KcapMcpReplacements.OldRegistration("mine")).IsNull();
    }

    [Test]
    [Arguments("kcap-memory", new[] { "mcp", "memory" }, "memory")]
    [Arguments("kcap-flows", new[] { "mcp", "flows", "--driver", "cursor" }, "flows")]
    [Arguments("kcap-pages", new[] { "mcp", "artefacts" }, "pages")]
    [Arguments("kcap-knowledge", new[] { "mcp", "--toolsets", "memory,knowledge" }, null)]
    [Arguments("kcap-memory", new[] { "mcp", "--toolsets", "memory" }, null)]
    [Arguments("kcap-memory", new[] { "mcp", "judge" }, null)]
    [Arguments("mine", new[] { "mcp", "memory" }, null)]
    [Arguments("kcap-memory", new string[0], null)]
    public async Task An_old_command_is_told_by_what_the_entry_runs(string name, string[] args, string? toolset) =>
        await Assert.That(KcapMcpReplacements.OldToolset(name, args)).IsEqualTo(toolset);
}
