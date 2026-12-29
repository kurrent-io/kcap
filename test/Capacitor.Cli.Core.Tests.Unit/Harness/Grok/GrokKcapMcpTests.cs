using System.Security.Cryptography;
using System.Text;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Grok;

public class GrokKcapMcpTests {
    [TempDir]
    public required TempDir Tmp { get; init; }

    GrokPaths Paths => new(new UserHome(Tmp.GetResolvedPath()), Tmp.GetResolvedPath());

    [Test]
    public async Task Install_registers_each_native_server_and_is_idempotent() {
        await Assert.That(GrokConfigToml.RegisterKcapMcpServers(Paths, () => "kcap")).IsEqualTo(TomlConfigFile.Outcome.Updated);
        var root = TomlConfigFile.Read(Paths.ConfigToml)!;
        var servers = (TomlTable)root["mcp_servers"]!;

        await Assert.That(servers.Keys).IsEquivalentTo(KcapMcpServers.All.Select(s => s.Name));
        var flows = (TomlTable)servers["kcap-flows"]!;
        await Assert.That(((TomlArray)flows["args"]!).Cast<string>()).IsEquivalentTo(["mcp", "flows", "--driver", "grok"]);
        await Assert.That(GrokConfigToml.RegisterKcapMcpServers(Paths, () => "kcap")).IsEqualTo(TomlConfigFile.Outcome.Unchanged);
    }

    [Test]
    public async Task An_upgrade_heals_its_own_superseded_arguments() {
        const string oldRegistration = """["kcap",["mcp","review","--old-option"],null]""";
        var marker = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(oldRegistration)));
        Tmp.CreateFile(["config.toml"], $$"""
            [mcp_servers.kcap-review]
            command = "kcap"
            args = ["mcp", "review", "--old-option"]
            [mcp_servers.kcap-review.env]
            KCAP_GROK_MCP_REGISTRATION = "{{marker}}"
            """);

        await Assert.That(GrokConfigToml.HasEnabledKcapMcpServers(Paths)).IsFalse();
        await Assert.That(GrokConfigToml.RegisterKcapMcpServers(Paths, () => "kcap")).IsEqualTo(TomlConfigFile.Outcome.Updated);
        await Assert.That(GrokConfigToml.HasEnabledKcapMcpServers(Paths)).IsTrue();
        await Assert.That(File.ReadAllText(Paths.ConfigToml)).DoesNotContain("--old-option");
    }

    [Test]
    public async Task Uninstall_preserves_manual_servers_and_edited_entries() {
        Tmp.CreateFile(["config.toml"], """
            [mcp_servers.kcap-review]
            command = "custom"
            """);
        GrokConfigToml.RegisterKcapMcpServers(Paths, () => "kcap");
        TomlConfigFile.Edit(Paths.ConfigToml, root => {
            var servers = (TomlTable)root["mcp_servers"]!;
            ((TomlTable)servers["kcap-plans"]!)["enabled"] = false;
            return true;
        });

        await Assert.That(GrokConfigToml.UnregisterKcapMcpServers(Paths)).IsEqualTo(TomlConfigFile.Outcome.Updated);
        var remaining = (TomlTable)TomlConfigFile.Read(Paths.ConfigToml)!["mcp_servers"]!;
        await Assert.That(remaining.Keys).IsEquivalentTo(["kcap-review", "kcap-plans"]);
        await Assert.That(((TomlTable)remaining["kcap-review"]!)["command"]).IsEqualTo("custom");
    }

    [Test]
    public async Task Install_restores_only_names_from_the_legacy_disable_ledger() {
        Tmp.CreateFile(["config.toml"], """disabled_mcp_servers = ["kcap-review", "kcap-plans", "custom"]""");
        var ledger = Tmp.CreateFile(["kcap-disabled-mcp-v1.json"], """["kcap-review"]""");

        await Assert.That(GrokConfigToml.RegisterKcapMcpServers(Paths, () => "kcap")).IsEqualTo(TomlConfigFile.Outcome.Updated);
        var root = TomlConfigFile.Read(Paths.ConfigToml)!;
        await Assert.That(((TomlArray)root["disabled_mcp_servers"]!).Cast<string>()).IsEquivalentTo(["kcap-plans", "custom"]);
        await Assert.That(File.Exists(ledger)).IsFalse();
    }

    [Test]
    public async Task Unreadable_config_does_not_consume_the_legacy_ledger() {
        Tmp.CreateFile(["config.toml"], "invalid = [");
        var ledger = Tmp.CreateFile(["kcap-disabled-mcp-v1.json"], """["kcap-review"]""");

        await Assert.That(GrokConfigToml.RegisterKcapMcpServers(Paths, () => "kcap")).IsEqualTo(TomlConfigFile.Outcome.Failed);
        await Assert.That(File.Exists(ledger)).IsTrue();
    }
}
