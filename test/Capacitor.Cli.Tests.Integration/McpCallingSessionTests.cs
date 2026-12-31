using System.Diagnostics;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Kiro;
using TUnit.Core.Enums;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>Kiro tells a server nothing of the session that calls it, so the server finds the session whose log holds
/// the call as pending on <c>kcap-{server}</c>, the name it is registered under.</summary>
[ExcludeOn(OS.Windows)] // Started through sh.
public class McpCallingSessionTests : IDisposable {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }
    [TempDir]         public required TempDir         Kiro    { get; init; }

    static readonly Guid Caller = Guid.Parse("846e2d1d-47db-4eb3-b18f-14bfe87219cd");

    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    [Test]
    [Arguments("workitems", "list_session_work")]
    [Arguments("plans", "get_plan")]
    public async Task A_call_without_a_session_acts_on_the_session_that_made_it(string server, string tool) {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        Kiro.CreateDir($"sessions/workspace/{KiroKasSessions.DirName(Caller)}");
        Kiro.CreateFile($"sessions/workspace/{KiroKasSessions.DirName(Caller)}/{KiroKasSessions.MessagesFile}", new JsonObject {
            ["payload"] = new JsonObject {
                ["type"] = "tool_call", ["toolCallId"] = "t1", ["title"] = $"@kcap-{server}/{tool}", ["args"] = new JsonObject(),
            },
        }.ToJsonString());

        using var launcher = Process.Start(StartInfo(server)) ?? throw new InvalidOperationException("Failed to start kcap process");
        using var budget   = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await launcher.WaitForExitAsync(budget.Token);

        await launcher.StandardInput.WriteLineAsync(new JsonObject {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject() },
        }.ToJsonString());
        launcher.StandardInput.Close();
        // The server holds the pipe until it exits, which it does once its input ends and the call is answered.
        await launcher.StandardOutput.ReadToEndAsync(budget.Token);

        await Assert.That(_server.LogEntries.Select(e => e.RequestMessage.Url)).Contains(p => p.Contains(Caller.ToString("N"), StringComparison.Ordinal));
    }

    /// <summary>The shell exits and leaves the server without a parent: a coding agent running this suite would otherwise
    /// be the nearest agent, and the call would not count as Kiro's.</summary>
    ProcessStartInfo StartInfo(string server) {
        var psi = KcapProcess.StartInfo(Daemons.Store, Config.Root);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("exec 3<&0; \"$@\" <&3 3<&- &");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add(psi.FileName);
        psi.ArgumentList.Add("mcp");
        psi.ArgumentList.Add(server);
        psi.FileName         = "/bin/sh";
        psi.WorkingDirectory = Kiro.Path;

        foreach (var name in (string[])["KCAP_SESSION_ID", "CLAUDE_CODE_SESSION_ID", "CODEX_THREAD_ID", "GROK_SESSION_ID", "KIRO_SESSION_ID", HostedAgent.DaemonAgentIdVar])
            psi.Environment.Remove(name);
        psi.Environment["KCAP_URL"]               = _server.Url!;
        psi.Environment["KIRO_HOME"]              = Kiro.Path;
        psi.Environment["KIRO_CUSTOM_USER_AGENT"] = "kiro";

        return psi;
    }
}
