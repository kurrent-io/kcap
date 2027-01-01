using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

public class KcapMcpToolsetsTests {
    [Test]
    public async Task Every_registered_server_has_one_of_the_toolsets() =>
        await Assert.That(KcapMcpServers.All.Select(s => s.Args[1])).IsEquivalentTo(KcapMcpToolsets.Names);

    [Test]
    public async Task Only_a_known_toolset_is_approved_and_only_for_its_own_server() {
        static bool Approved(params string[] args) => new KcapMcpServer("kcap-plans", args, NeedsProjectCwd: false, null).AutoApprove;

        await Assert.That(KcapMcpToolsets.AutoApproved.Except(KcapMcpToolsets.Names)).IsEmpty();
        await Assert.That(Approved("mcp", "plans")).IsTrue();
        await Assert.That(Approved("mcp", "memory")).IsFalse();
        await Assert.That(Approved("mcp", "judge")).IsFalse();
        await Assert.That(Approved("mcp")).IsFalse();
    }
}
