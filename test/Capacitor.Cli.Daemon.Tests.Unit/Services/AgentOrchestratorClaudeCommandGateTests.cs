using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A Claude agent's composer commands are judged from the moment the agent can be reached, and the list they
/// are judged by reaches the server only once the server holds the agent, which drops a list for one it does not.</summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorClaudeCommandGateTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string Listing =
        """{"type":"control_response","response":{"subtype":"success","request_id":"kcap-command-probe","response":{"commands":[""" +
        """{"name":"model","description":"","argumentHint":"[model]","builtin":true},""" +
        """{"name":"kcap:recap","description":"","argumentHint":"[id]"}]}}}""";

    static AgentOrchestrator Build(CaptureServerConnection server, BinaryProbe? binaries = null) =>
        AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(new OneChunkThenBlockPtyProcess()),
            new Dictionary<string, IHostedAgentLauncher> { ["claude"] = new SpyHostedAgentLauncher("claude", cliPath: "spy-claude") },
            harnessBinaries: binaries);

    [Test, ExcludeOn(OS.Windows)]
    public async Task A_launch_gates_its_composer_before_the_server_holds_it_and_reports_the_list_once_it_does() {
        var bin = Tmp.CreateDir("bin");
        bin.CreateExecutable("claude", $"#!/bin/sh\ncat > /dev/null\necho '{Listing}'\n");
        using var repo = GitRepo.CreateWithCommit();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server  = new CaptureServerConnection { AgentRegisteredEntered = entered, AgentRegisteredGate = held };
        await using var orch = Build(server, BinaryProbe.Searching(bin.Path));

        var launching = orch.HandleLaunchAgentForTest(new LaunchAgentCommand(
            AgentId: "gated", Prompt: "hi", Model: "opus", Effort: null, RepoPath: repo,
            Tools: null, AttachmentIds: null, Vendor: "claude", Borrowed: true, BorrowCwd: repo));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Released however the checks end: a launch left inside its registration holds the orchestrator's disposal.
        try {
            var gate = orch.GetAgentForTest("gated")!.TerminalOnlyCommands;
            await Assert.That(gate).IsNotNull();
            await Assert.That(await gate!.RefusalAsync("/model opus", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
            await Assert.That(await gate.RefusalAsync("/kcap:recap", CancellationToken.None)).IsNull();
            await Assert.That(orch.GetAgentForTest("gated")!.Commands!.Select(c => c.Name)).IsEquivalentTo(["kcap:recap"]);
            int reported;
            lock (server.CommandReports) reported = server.CommandReports.Count;
            await Assert.That(reported).IsEqualTo(0);
        } finally {
            held.TrySetResult();
        }

        await launching;

        await WaitHarness.PollUntilAsync(() => { lock (server.CommandReports) return server.CommandReports.Contains("gated"); });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_local_spawn_gates_its_composer_unless_it_is_private(bool isPrivate) {
        var cwd = Tmp.CreateDir("repo");
        await using var orch = Build(new CaptureServerConnection());

        var readBuf = new MemoryStream();
        await FrameCodec.WriteAsync(readBuf, LocalFrame.Detach(), default);
        readBuf.Position = 0;
        await using var client = new DuplexTestStream(readBuf, new MemoryStream());
        await orch.HandleLocalSpawnAsync(FrameCodec.Spawn("claude", WorkLocation.BorrowedCwd, isPrivate, cwd, [], 80, 24), client, default);

        var agent = orch.GetAgentForTest(orch.SnapshotAgentsForStatus().Single().Id)!;
        await Assert.That(agent.TerminalOnlyCommands is not null).IsEqualTo(!isPrivate);
    }
}
