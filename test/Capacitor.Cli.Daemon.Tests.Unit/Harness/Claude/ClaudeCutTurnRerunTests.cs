using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>A Claude restart resume asked to rerun a cut turn starts Claude with its own switch for that: Claude then
/// answers the prompt its transcript ends on unanswered, instead of resuming idle. Verified against Claude Code 2.1.309.</summary>
public class ClaudeCutTurnRerunTests {
    const string Variable = "CLAUDE_CODE_RESUME_INTERRUPTED_TURN";

    [TempHome] public required TempHome Home { get; init; }

    [Test]
    [Arguments(true, "0b6c2f0e-6f51-4d0a-9d38-6f0a3f1d2c4b", "1")]
    [Arguments(false, "0b6c2f0e-6f51-4d0a-9d38-6f0a3f1d2c4b", null)]
    [Arguments(true, null, null)]
    public async Task Only_a_resume_asked_to_rerun_its_cut_turn_sets_claudes_switch(bool rerun, string? resumeSession, string? expected) {
        var pty     = new SpyPtyProcessFactory();
        var factory = new PtyHostedAgentRuntimeFactory(
            new ClaudeLauncher(new DaemonConfig { ClaudePath = "claude" }, TestHarnesses.Under(Home), NullLogger<ClaudeLauncher>.Instance),
            pty, NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home);
        var worktree = Home.CreateDir("wt");

        var start = await factory.StartAsync(new RuntimeStartContext(
            AgentId: "member-1", Vendor: "claude", SourceRepoPath: worktree, Worktree: new WorktreeInfo(worktree, "wt", worktree),
            Prompt: "", Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null,
            Cols: 120, Rows: 40, ServerUrl: "", DaemonBridgeUrl: null, CapacitorPath: "kcap",
            ResumeSessionId: resumeSession, RerunsCutTurn: rerun), CancellationToken.None);
        await start.Runtime.DisposeAsync();

        await Assert.That(pty.LastEnv!.GetValueOrDefault(Variable)).IsEqualTo(expected);
    }
}
