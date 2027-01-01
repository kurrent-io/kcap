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
/// the call as pending on a server of kcap's.</summary>
[ExcludeOn(OS.Windows)] // Started through sh.
public class McpCallingSessionTests : IDisposable {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }
    [TempDir]         public required TempDir         Kiro    { get; init; }

    static readonly Guid Caller = Guid.Parse("846e2d1d-47db-4eb3-b18f-14bfe87219cd");

    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    const string Work = "--toolsets workitems,plans,sessions,review,handoff,analytics";

    [Test]
    [Arguments("workitems", "kcap-workitems", "list_session_work")]
    [Arguments("plans", "kcap-plans", "get_plan")]
    [Arguments(Work, "kcap-work", "list_session_work")]
    [Arguments(Work, "kcap-work", "get_plan")]
    [Arguments("--toolsets plans,review", "kcap-work", "get_plan")]
    [Arguments("--toolsets plans,memory", "kcap", "get_plan")]
    [Arguments("plans", "kcap-mine", "get_plan")]
    public async Task A_call_without_a_session_acts_on_the_session_that_made_it(string arguments, string registeredAs, string tool) =>
        await Assert.That(await UrlsAskedForAsync(arguments, registeredAs, tool)).Contains(p => p.Contains(Caller.ToString("N"), StringComparison.Ordinal));

    /// <summary>The log names a server as Kiro's config does, and only a name starting with kcap is known to be kcap's.</summary>
    [Test]
    [Arguments("plans", "my-plans")]
    [Arguments("--toolsets plans", "my-plans")]
    [Arguments("--toolsets plans,memory", "my-mix")]
    public async Task A_call_pending_under_another_name_names_no_session(string arguments, string registeredAs) =>
        await Assert.That((await UrlsAskedForAsync(arguments, registeredAs, "get_plan")).Where(p => p.Contains(Caller.ToString("N"), StringComparison.Ordinal))).IsEmpty();

    /// <param name="registeredAs">The server the caller's log says the call is pending on.</param>
    async Task<IReadOnlyList<string>> UrlsAskedForAsync(string arguments, string registeredAs, string tool) {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        Kiro.CreateDir($"sessions/workspace/{KiroKasSessions.DirName(Caller)}");
        Kiro.CreateFile($"sessions/workspace/{KiroKasSessions.DirName(Caller)}/{KiroKasSessions.MessagesFile}", new JsonObject {
            ["payload"] = new JsonObject {
                ["type"] = "tool_call", ["toolCallId"] = "t1", ["title"] = $"@{registeredAs}/{tool}", ["args"] = new JsonObject(),
            },
        }.ToJsonString());

        using var launcher = Process.Start(StartInfo(arguments)) ?? throw new InvalidOperationException("Failed to start kcap process");
        using var budget   = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await launcher.WaitForExitAsync(budget.Token);

        await launcher.StandardInput.WriteLineAsync(new JsonObject {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject() },
        }.ToJsonString());
        launcher.StandardInput.Close();
        // The server holds the pipe until it exits, which it does once its input ends and the call is answered.
        var answer = await launcher.StandardOutput.ReadToEndAsync(budget.Token);
        await Assert.That(answer).Contains("\"id\":1");

        return [.. _server.LogEntries.Select(e => e.RequestMessage.Url)];
    }

    /// <summary>The shell exits and leaves the server without a parent: a coding agent running this suite would otherwise
    /// be the nearest agent, and the call would not count as Kiro's.</summary>
    ProcessStartInfo StartInfo(string arguments) {
        var psi = KcapProcess.StartInfo(Daemons.Store, Config.Root);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("exec 3<&0; \"$@\" <&3 3<&- &");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add(psi.FileName);
        psi.ArgumentList.Add("mcp");
        foreach (var argument in arguments.Split(' ')) psi.ArgumentList.Add(argument);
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
