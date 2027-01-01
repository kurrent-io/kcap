using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>
/// The turn boundaries a daemon-hosted Claude session reports to its daemon, which is how the daemon learns a
/// message it typed arrived. Each event runs the real <c>kcap</c> with exactly the commands the plugin manifest
/// gives it, so a notice sent only from a handler the manifest never reaches for that event fails here.
/// </summary>
public class ClaudeHookTurnRelayTests : IDisposable {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    readonly WireMockServer _server = WireMockServer.Start();
    readonly WireMockServer _bridge = WireMockServer.Start();
    readonly List<Process> _spawned = [];

    public void Dispose() {
        _server.Stop();
        _bridge.Stop();
        foreach (var p in _spawned) { try { p.Kill(); } catch { /* ignored */ } p.Dispose(); }
    }

    const string Sid = "5b0d4f7e2a9c4e1b8d3f6a2c9e7b1d40";
    const string Route = "/tok/claude/input-wait";

    static IEnumerable<string[]> ManifestCommands(string eventName, [CallerFilePath] string here = "") {
        var dir = Path.GetDirectoryName(here);
        while (dir is not null && !File.Exists(Path.Combine(dir, "Capacitor.slnx"))) dir = Path.GetDirectoryName(dir);
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(dir!, "kcap", "hooks", "hooks.json")))!["hooks"]!;

        return manifest[eventName]!.AsArray()
            .Where(entry => entry!["matcher"]?.GetValue<string>() is null or "*")
            .SelectMany(entry => entry!["hooks"]!.AsArray())
            .Select(h => h!["command"]!.GetValue<string>().Split(' ')[1..]);
    }

    async Task RunHookAsync(string[] args, string payload) {
        var psi = KcapProcess.StartInfo(Daemons.Store, Config.Root, args);
        psi.WorkingDirectory = Config.Directory;
        psi.Environment["KCAP_URL"] = _server.Url!;
        psi.Environment["KCAP_RENDERED_AGENT"] = "0";
        psi.Environment["KCAP_AGENT_ID"] = "agent-1";
        psi.Environment["KCAP_DAEMON_URL"] = $"http://127.0.0.1:{_bridge.Ports[0]}/tok";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start kcap");
        _spawned.Add(process);
        try { await process.StandardInput.WriteAsync(payload.AsMemory(), cts.Token); }
        catch (IOException) { }
        finally { try { process.StandardInput.Close(); } catch (IOException) { } }
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        await Task.WhenAll(stdout, stderr);
        await process.WaitForExitAsync(cts.Token);
    }

    [Test]
    [Arguments("UserPromptSubmit", false)]
    [Arguments("PreToolUse", false)]
    [Arguments("Stop", true)]
    public async Task Each_turn_boundary_the_manifest_wires_reaches_the_daemon_once(string eventName, bool waiting) {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json").WithBody("""{"provider":"None"}"""));
        _server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        _bridge.Given(Request.Create().WithPath(Route).UsingPost()).RespondWith(Response.Create().WithStatusCode(204));
        var cwd = JsonValue.Create(Config.Directory).ToJsonString();
        var payload = $$"""
            {"hook_event_name":"{{eventName}}","session_id":"{{Sid}}","cwd":{{cwd}},"prompt":"hello",
             "tool_name":"Read","tool_input":{"file_path":"README.md"} }
            """;

        foreach (var args in ManifestCommands(eventName)) await RunHookAsync(args, payload);

        var relayed = _bridge.LogEntries.Where(e => e.RequestMessage.Path == Route).ToList();
        await Assert.That(relayed).HasSingleItem();
        var body = JsonNode.Parse(relayed[0].RequestMessage.Body!)!;
        await Assert.That(body["waiting"]!.GetValue<bool>()).IsEqualTo(waiting);
        await Assert.That(body["agent_id"]!.GetValue<string>()).IsEqualTo("agent-1");
        await Assert.That(body["session_id"]!.GetValue<string>()).IsEqualTo(Sid);
    }
}
