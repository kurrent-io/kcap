using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

public class McpCanonicalContractTests {
    static string[] Keys(string file) =>
        [.. ((JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(RepoTree.KcapDir(), file)))!["mcpServers"]!)
            .Select(kv => kv.Key)];

    [Test]
    public async Task Bundled_claude_mcp_json_matches_the_canonical_list() {
        await Assert.That(Keys(".mcp.json"))
            .IsEquivalentTo(KcapMcpServers.All.Select(s => s.Name).ToArray());
    }

    [Test]
    public async Task Every_canonical_server_has_a_description() {
        // Every canonical server carries a Description: a null one is a silent
        // routing/discoverability gap.
        foreach (var s in KcapMcpServers.All) {
            await Assert.That(string.IsNullOrWhiteSpace(s.Description))
                .IsFalse().Because($"{s.Name} must have a non-empty Description");
        }
    }

    [Test]
    public async Task Every_bundled_claude_mcp_server_has_a_description() {
        var servers = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(RepoTree.KcapDir(), ".mcp.json")))!["mcpServers"]!;
        foreach (var (name, node) in servers) {
            await Assert.That(string.IsNullOrWhiteSpace(node?["description"]?.GetValue<string>()))
                .IsFalse().Because($"{name} in .mcp.json must have a non-empty description");
        }
    }

    [Test]
    public async Task Bundled_codex_mcp_json_matches_the_codex_subset() {
        await Assert.That(Keys(".codex-mcp.json"))
            .IsEquivalentTo(KcapMcpServers.ForCodex.Select(s => s.Name).ToArray());
    }

    [Test]
    public async Task Bundled_cursor_mcp_json_matches_the_cursor_subset() {
        await Assert.That(Keys(".cursor-mcp.json"))
            .IsEquivalentTo(KcapMcpServers.ForCursor.Select(s => s.Name).ToArray());
    }

    /// <summary>Codex reads a plugin descriptor's entries into the same server config as
    /// config.toml, so the bundled descriptor must carry every tool timeout the TOML writer emits.</summary>
    [Test]
    public async Task Bundled_codex_mcp_json_carries_each_servers_tool_timeout() {
        var servers = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(RepoTree.KcapDir(), ".codex-mcp.json")))!["mcpServers"]!;

        foreach (var server in KcapMcpServers.ForCodex) {
            var written = servers[server.Name]!["tool_timeout_sec"];

            if (server.ToolTimeout is { } timeout)
                await Assert.That(written!.GetValue<long>()).IsEqualTo((long)timeout.TotalSeconds).Because(server.Name);
            else
                await Assert.That(written).IsNull().Because($"{server.Name} bounds no long call");
        }
    }

    /// <summary>Installing the plugin points an entry at the kcap binary only while its args are the canonical ones.</summary>
    [Test]
    [Arguments(".mcp.json")]
    [Arguments(".codex-mcp.json")]
    [Arguments(".cursor-mcp.json")]
    public async Task Every_bundled_entry_starts_its_server_with_the_canonical_args(string file) {
        var servers = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(RepoTree.KcapDir(), file)))!["mcpServers"]!;

        foreach (var server in KcapMcpServers.All)
            await Assert.That(string.Join(' ', servers[server.Name]!["args"]!.AsArray().Select(a => (string)a!)))
                .IsEqualTo(string.Join(' ', server.Args)).Because(server.Name);
    }

    [Test]
    public async Task Codex_and_cursor_get_every_toolset() {
        foreach (var servers in new[] { KcapMcpServers.ForCodex, KcapMcpServers.ForCursor })
            await Assert.That(servers.SelectMany(s => s.Toolsets)).IsEquivalentTo(KcapMcpToolsets.Names);
    }
}
