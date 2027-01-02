using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Pi;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Pi;

/// <summary>
/// Covers the Pi MCP-bridge extension installer: kcap-mcp.ts write/remove
/// + the version-marker helpers, and content assertions on the embedded bridge. Pi
/// has no built-in MCP, so kcap ships a second TypeScript extension that spawns the
/// <c>kcap mcp &lt;name&gt;</c> servers and registers their tools. It's a sibling of
/// the live-ingest extension with a DISTINCT marker so the two install independently.
/// </summary>
public class PiMcpExtensionInstallerTests {
    [Test]
    public async Task install_writes_extension_and_marker() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("extensions", "kcap-mcp.ts");

        var ok = PiMcpExtensionInstaller.Install(path);
        await Assert.That(ok).IsTrue();
        await Assert.That(File.Exists(path)).IsTrue();

        await Assert.That(PiMcpExtensionInstaller.IsInstalled(path)).IsTrue();
        await Assert.That(PiMcpExtensionInstaller.ReadMarker(path)).IsEqualTo(CapacitorVersion.Current());
    }

    [Test]
    public async Task embedded_bridge_has_the_required_shape() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("extensions", "kcap-mcp.ts");
        PiMcpExtensionInstaller.Install(path);

        var content = await File.ReadAllTextAsync(path);

        // Async factory (pi awaits it before session_start → tools ready turn 1).
        await Assert.That(content).Contains("export default async function");
        await Assert.That(content).Contains("""
            const KCAP_MCP_SERVERS: Record<string, string[]> = {"work": ["mcp", "--toolsets", "workitems,plans,sessions,review,handoff,analytics"], "knowledge": ["mcp", "--toolsets", "memory,knowledge"], "sharing": ["mcp", "--toolsets", "pages,sharing,pass"], "flows": ["mcp", "--toolsets", "flows"]};
            """);
        // MCP handshake incl. the mandatory notifications/initialized.
        await Assert.That(content).Contains("initialize");
        await Assert.That(content).Contains("notifications/initialized");
        await Assert.That(content).Contains("tools/list");
        await Assert.That(content).Contains("tools/call");
        // Registers each tool as a Pi tool with the all-underscore name.
        await Assert.That(content).Contains("pi.registerTool");
        await Assert.That(content).Contains("\"kcap_\" + server + \"_\"");
        // Session-scoped lifecycle: register-once guard + holder + respawn on session_start.
        await Assert.That(content).Contains("function startBridge");
        await Assert.That(content).Contains("function stopBridge");
        await Assert.That(content).Contains("session_shutdown");
        // A hosted Pi launch waits on session_start, so the retry there must not hold it.
        await Assert.That(content).Contains("void startBridge().then(ensureReachable);");
        // Parallel, bounded startup (four hung servers ⇒ ~one timeout, not 4×).
        await Assert.That(content).Contains("Promise.all");
        // Teardown ladder EOF → SIGTERM → SIGKILL, plus a globalThis-guarded sync exit backstop.
        await Assert.That(content).Contains("SIGTERM");
        await Assert.That(content).Contains("SIGKILL");
        await Assert.That(content).Contains("process.on(\"exit\"");
        await Assert.That(content).Contains("__kcapPiMcpBridge");
        // MCP isError → Pi tool failure (execute throws).
        await Assert.That(content).Contains("result.isError");
        await Assert.That(content).Contains("throw new Error");
        // Dependency-free spawn of the stdio servers.
        await Assert.That(content).Contains("node:child_process");
        await Assert.That(content).Contains("new McpStdioClient(args.slice(1).join(\" \"), \"kcap\", args, {})");
    }

    /// <summary>Pins the on-demand surface: only memory search and get are declared up front, the rest wait for
    /// tool_search, which the bridge activates itself because Pi starts it inactive.</summary>
    [Test]
    public async Task bridge_defers_all_but_the_memory_lookup_tools() {
        var content = PiMcpExtensionInstaller.ExtensionContent;

        await Assert.That(content).Contains("const KCAP_DIRECT_TOOLS = new Set([\"kcap_knowledge_search_memories\", \"kcap_knowledge_get_memory\"]);");
        await Assert.That(content).Contains("exposure: direct ? \"direct\" : \"deferred\",");
        await Assert.That(content).Contains("t.name === \"tool_search\" && t.exposure !== \"hidden\"");
        await Assert.That(content).Contains("if (active.includes(\"tool_search\")) return;");
        await Assert.That(content).Contains("pi.setActiveTools([...active, ...missing]);");
        // Tool search ranks a tool by its namespace too, so each carries its server's description.
        await Assert.That(content).Contains("\"knowledge\": \"Team memory, retained facts and curated skills: ");
    }

    [Test]
    public async Task marker_is_distinct_from_the_ingest_extension_marker() {
        // The bridge and the ingest extension live in the same dir; a shared marker
        // would make one clobber the other's version tracking.
        await Assert.That(PiMcpExtensionInstaller.MarkerFileName)
            .IsNotEqualTo(PiExtensionInstaller.MarkerFileName);
    }

    [Test]
    public async Task is_installed_true_when_only_marker_present() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("extensions", "kcap-mcp.ts");
        var dir  = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, PiMcpExtensionInstaller.MarkerFileName), "9.9.9");

        await Assert.That(PiMcpExtensionInstaller.IsInstalled(path)).IsTrue();
        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    public async Task remove_deletes_extension_and_marker() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("extensions", "kcap-mcp.ts");
        PiMcpExtensionInstaller.Install(path);

        var removed = PiMcpExtensionInstaller.Remove(path);
        await Assert.That(removed).IsTrue();
        await Assert.That(File.Exists(path)).IsFalse();
        await Assert.That(PiMcpExtensionInstaller.IsInstalled(path)).IsFalse();
    }

    [Test]
    public async Task remove_returns_false_when_absent() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("extensions", "kcap-mcp.ts");

        await Assert.That(PiMcpExtensionInstaller.Remove(path)).IsFalse();
    }

    /// <summary>A re-run of setup must not rewrite a current file, or it reports a change that never happened.</summary>
    [Test]
    public async Task apply_leaves_a_current_file_untouched_and_reports_unchanged() {
        using var tmp  = new TempDir();
        var       path = tmp.PathTo("extensions", "kcap-mcp.ts");
        await Assert.That(PiMcpExtensionInstaller.Apply(path)).IsEqualTo(SettingsEdit.Changed);

        var before = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, before);

        await Assert.That(PiMcpExtensionInstaller.Apply(path)).IsEqualTo(SettingsEdit.Unchanged);
        await Assert.That(File.GetLastWriteTimeUtc(path)).IsEqualTo(before);
    }

    [Test]
    public async Task apply_rewrites_an_edited_file_or_a_stale_marker() {
        using var tmp  = new TempDir();
        var       path = tmp.PathTo("extensions", "kcap-mcp.ts");
        PiMcpExtensionInstaller.Apply(path);

        await File.WriteAllTextAsync(path, "// edited");
        await Assert.That(PiMcpExtensionInstaller.Apply(path)).IsEqualTo(SettingsEdit.Changed);
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(PiMcpExtensionInstaller.ExtensionContent);

        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, PiMcpExtensionInstaller.MarkerFileName), "0.0.1");
        await Assert.That(PiMcpExtensionInstaller.Apply(path)).IsEqualTo(SettingsEdit.Changed);
        await Assert.That(PiMcpExtensionInstaller.ReadMarker(path)).IsEqualTo(CapacitorVersion.Current());
    }
}
