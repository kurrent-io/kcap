using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Core.Harness.Pi;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Tests.Unit.SessionStartMemory;

// Availability reads the hermetic registry, which consults no override variable — so this needs no
// parallel constraint.
public class McpServerNudgeAvailabilityPlansTests {
    [TempHome] public required TempHome Home { get; init; }

    HarnessRegistry Harnesses => TestHarnesses.Under(Home);

    [Test]
    public async Task Pi_extension_listing_plans_is_available_and_one_without_is_not() {
        var extension = Path.GetRelativePath(Home.Path, Harnesses.Of<PiHarness>().Paths.KcapMcpExtension);

        Home.CreateFile(extension, """const KCAP_MCP_SERVERS = ["review", "workitems", "plans"];""");
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Pi, Harnesses, "plans")).IsTrue();

        Home.CreateFile(extension, """const KCAP_MCP_SERVERS = ["review", "workitems"];""");
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Pi, Harnesses, "plans")).IsFalse();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Pi, Harnesses, "workitems")).IsTrue();
    }

    [Test]
    public async Task The_pi_extension_kcap_installs_makes_every_toolset_available() {
        var extension = Path.GetRelativePath(Home.Path, Harnesses.Of<PiHarness>().Paths.KcapMcpExtension);
        Home.CreateFile(extension, PiMcpExtensionInstaller.ExtensionContent);

        foreach (var toolset in KcapMcpToolsets.Names)
            await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Pi, Harnesses, toolset)).IsTrue().Because(toolset);

        Home.CreateFile(extension, PiMcpExtensionInstaller.ExtensionContent.Replace("workitems,plans,", "workitems,"));
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Pi, Harnesses, "plans")).IsFalse();
    }

    [Test]
    public async Task Kiro_honors_the_disabled_flag() {
        var settings = Path.GetRelativePath(Home.Path, Harnesses.Of<KiroHarness>().Paths.SettingsMcpJson);

        Home.CreateFile(settings, """{"mcpServers":{"kcap-plans":{"command":"kcap","args":["mcp","plans"],"disabled":true}}}""");
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Kiro, Harnesses, "plans")).IsFalse();

        Home.CreateFile(settings, """{"mcpServers":{"kcap-plans":{"command":"kcap","args":["mcp","plans"],"disabled":"true"}}}""");
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Kiro, Harnesses, "plans")).IsFalse();

        Home.CreateFile(settings, """{"mcpServers":{"kcap-plans":{"command":"kcap","args":["mcp","plans"],"disabled":false}}}""");
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Kiro, Harnesses, "plans")).IsTrue();
    }

    [Test]
    [Arguments("mcpServers")]
    [Arguments("mcp_servers")]
    public async Task Muse_reads_either_spelling_of_its_server_block(string blockKey) {
        Home.CreateFile(Path.GetRelativePath(Home.Path, Harnesses.Of<MuseHarness>().Paths.SettingsJson),
            $$"""{"schema_version":1,"{{blockKey}}":{"kcap-plans":{"command":"kcap","args":["mcp","plans"]} } }""");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Muse, Harnesses, "plans")).IsTrue();
    }

    /// <summary>Muse loads no server from a settings file holding both spellings of its block.</summary>
    [Test]
    public async Task Muse_reports_nothing_from_a_file_holding_both_spellings() {
        Home.CreateFile(Path.GetRelativePath(Home.Path, Harnesses.Of<MuseHarness>().Paths.SettingsJson),
            """{"schema_version":1,"mcpServers":{"kcap-plans":{"command":"kcap","args":["mcp","plans"]}},"mcp_servers":{}}""");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Muse, Harnesses, "plans")).IsFalse();
    }

    /// <summary>An enabled plugin whose materialized .mcp.json predates kcap-plans must not nudge
    /// toward it, while the server it does carry stays available.</summary>
    [Test]
    public async Task Claude_requires_the_server_in_the_installed_plugins_mcp_json() {
        var claude  = Home.CreateDir(".claude");
        var plugins = claude.CreateDir("plugins");
        var install = plugins.CreateDir("cache", "kcap");

        claude.CreateFile("settings.json", """{"enabledPlugins":{"kcap@kcap":true}}""");
        plugins.CreateFile("installed_plugins.json", new JsonObject {
            ["plugins"] = new JsonObject {
                ["kcap@kcap"] = new JsonArray(new JsonObject { ["scope"] = "user", ["installPath"] = install.Path })
            }
        }.ToJsonString());
        install.CreateFile(".mcp.json", """{"mcpServers":{"kcap-workitems":{"command":"kcap","args":["mcp","workitems"]}}}""");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, Harnesses, "workitems")).IsTrue();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, Harnesses, "plans")).IsFalse();

        install.CreateFile(".mcp.json", """{"mcpServers":{"kcap-workitems":{},"kcap-plans":{"command":"kcap","args":["mcp","plans"]}}}""");
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, Harnesses, "plans")).IsTrue();
    }

    [Test]
    public async Task Claude_without_an_installed_payload_suppresses_every_server() {
        Home.CreateDir(".claude").CreateFile("settings.json", """{"enabledPlugins":{"kcap@kcap":true}}""");

        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, Harnesses, "plans")).IsFalse();
        await Assert.That(McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, Harnesses, "workitems")).IsFalse();
    }
}
