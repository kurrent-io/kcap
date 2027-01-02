using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

public class KcapMcpToolsetsTests {
    [Test]
    public async Task Every_toolset_is_registered_on_one_server() =>
        await Assert.That(KcapMcpServers.All.SelectMany(s => s.Toolsets)).IsEquivalentTo(KcapMcpToolsets.Names);

    [Test]
    public async Task A_server_is_approved_only_when_every_toolset_it_has_is_known_and_approved() {
        static bool Approved(params string[] args) => new KcapMcpServer("kcap-plans", args, NeedsProjectCwd: false, null).AutoApprove;

        await Assert.That(KcapMcpToolsets.AutoApproved.Except(KcapMcpToolsets.Names)).IsEmpty();
        await Assert.That(Approved("mcp", "--toolsets", "plans")).IsTrue();
        await Assert.That(Approved("mcp", "--toolsets", "plans,sessions")).IsTrue();
        await Assert.That(Approved("mcp", "--toolsets", "plans,memory")).IsFalse();
        await Assert.That(Approved("mcp", "--toolsets", "plans,judge")).IsFalse();
        await Assert.That(Approved("mcp", "--toolsets")).IsFalse();
        await Assert.That(Approved("mcp", "--toolsets", "")).IsFalse();
        await Assert.That(Approved("mcp", "plans")).IsTrue();
        await Assert.That(Approved("mcp", "memory")).IsFalse();
        await Assert.That(Approved("mcp", "judge")).IsFalse();
        await Assert.That(Approved("mcp")).IsFalse();
    }
}
