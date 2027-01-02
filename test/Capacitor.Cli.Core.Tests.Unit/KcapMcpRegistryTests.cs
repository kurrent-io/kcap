using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit;

public class KcapMcpRegistryTests {
    const string ReadOnlyWork = "mcp --toolsets workitems,plans,sessions,review,handoff,analytics --read-only";

    /// <summary>Each launch as its server and its arguments.</summary>
    static string[] Launches(params string?[] allowlist) =>
        [.. KcapMcpRegistry.ResolveAll(allowlist, out _).Select(d => $"{d.Id}: {string.Join(' ', d.Args)}")];

    /// <summary>A name gives the tools it gave while it was a server of its own, except that the work server never comes
    /// with a tool that writes. A stored definition must not gain a write from the servers being merged.</summary>
    [Test]
    [Arguments("kcap-work",      "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-workitems", "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-plans",     "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-sessions",  "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-review",    "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-handoff",   "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-analytics", "kcap-work: " + ReadOnlyWork)]
    [Arguments("kcap-memory",    "kcap-knowledge: mcp --toolsets memory")]
    [Arguments("kcap-knowledge", "kcap-knowledge: mcp --toolsets knowledge")]
    [Arguments("kcap-pages",     "kcap-sharing: mcp --toolsets pages")]
    [Arguments("kcap-artefacts", "kcap-sharing: mcp --toolsets pages")]
    [Arguments("kcap-sharing",   "kcap-sharing: mcp --toolsets sharing")]
    [Arguments("kcap-pass",      "kcap-sharing: mcp --toolsets pass")]
    [Arguments("kcap-flows",     "kcap-flows: mcp --toolsets flows")]
    [Arguments(" KCAP-Review ",  "kcap-work: " + ReadOnlyWork)]
    public async Task A_name_launches_its_own_toolset_and_work_only_to_read(string name, string launch) =>
        await Assert.That(Launches(name)).IsEquivalentTo([launch]);

    [Test]
    public async Task Names_for_one_server_join_into_one_launch() {
        await Assert.That(Launches("kcap-review", "kcap-sessions", "kcap-work", "kcap-review")).IsEquivalentTo([$"kcap-work: {ReadOnlyWork}"]);
        await Assert.That(Launches("kcap-sharing", "kcap-pages", "kcap-artefacts")).IsEquivalentTo(["kcap-sharing: mcp --toolsets pages,sharing"]);
        await Assert.That(Launches("kcap-knowledge", "kcap-pages", "kcap-memory"))
            .IsEquivalentTo(["kcap-knowledge: mcp --toolsets memory,knowledge", "kcap-sharing: mcp --toolsets pages"]);
    }

    [Test]
    public async Task Only_flows_starts_flows() {
        foreach (var descriptor in KcapMcpRegistry.ResolveAll(KcapMcpRegistry.AllNames, out _))
            await Assert.That(descriptor.StartsFlows).IsEqualTo(descriptor.Id == "kcap-flows").Because(descriptor.Id);

        foreach (var name in KcapMcpRegistry.AllNames)
            await Assert.That(KcapMcpRegistry.Resolve(name)!.StartsFlows).IsEqualTo(name == "kcap-flows").Because(name);
    }

    [Test]
    public async Task The_servers_a_harness_registers_and_every_name_they_replaced_can_be_allowed() =>
        await Assert.That(KcapMcpRegistry.AllNames)
            .IsEquivalentTo([.. KcapMcpServers.All.Select(s => s.Name), .. KcapMcpReplacements.ByOldName.Keys]);

    /// <summary>The result channel is injected by the launcher and never allowlisted.</summary>
    [Test]
    public async Task An_unknown_name_is_reported_and_not_launched() {
        var launches = KcapMcpRegistry.ResolveAll(["unknown", null, " ", "kcap-flow-result", "kcap-judge", "kcap-pages"], out var unknown);

        await Assert.That(launches.Select(d => d.Id)).IsEquivalentTo(["kcap-sharing"]);
        await Assert.That(unknown).IsEquivalentTo(["unknown", "(null)", " ", "kcap-flow-result", "kcap-judge"]);
    }

    [Test]
    [Arguments("unknown-server")]
    [Arguments("kcap-flow-result")]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments(null)]
    public async Task Resolve_gives_null_for_a_name_that_is_no_server(string? name) =>
        await Assert.That(KcapMcpRegistry.Resolve(name)).IsNull();
}
