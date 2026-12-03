using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>A machine with only the ChatGPT desktop app: no <c>codex</c> on PATH, so the launcher
/// spawns the CLI the app bundles.</summary>
public class CodexLauncherBundledCliTests {
    [TempDir] public required TempDir Apps { get; init; }

    CodexLauncher Launcher(Func<string, string?>? resolveVersion = null) =>
        new(new DaemonConfig { Name = "t", ServerUrl = "http://127.0.0.1:1", CapacitorPath = "/opt/kcap", Binaries = TestBinaries.None },
            HarnessRegistry.Over(TestBinaries.None, DesktopAppProbe.Searching(Apps.Path),
                CodexHarness.Over(new CodexPaths(new UserHome("/nonexistent-home"), null))),
            NullLogger<CodexLauncher>.Instance) {
            ReadInheritedMcpServers = static _ => [],
            ResolveCodexVersion     = resolveVersion ?? (static _ => "0.172.0"),
        };

    static LauncherContext ReviewerCtx() => new(
        AgentId: "agent-xyz", SourceRepoPath: "/tmp/repo",
        Worktree: new WorktreeInfo(Path: "/tmp/wt", Branch: "wt-branch", SourceRepo: "/tmp/repo"),
        Prompt: null, Model: "gpt-5.3-codex", Effort: null, Tools: null, IsReview: false, IsReviewFlow: true,
        Review: null, ReviewLaunch: null) { McpAllowlist = ["kcap-sessions"] };

    [Before(Test)]
    public void NotOnWindows() => Skip.When(OperatingSystem.IsWindows(), "macOS bundle layout");

    [Test]
    public async Task Launches_and_advertises_the_chatgpt_apps_codex() {
        var exe = Apps.CreateExecutable(
            Path.Combine("ChatGPT.app", "Contents", "Resources", "codex-cli", "bin", "codex"), "#!/bin/sh\n");
        var launcher = Launcher();

        await Assert.That(launcher.CliPath).IsEqualTo(exe);
        await Assert.That(launcher.IsAvailable()).IsTrue();
    }

    /// <summary>The env_vars gate reads the version of the Codex that launches, the app's bundled one here, and probes it
    /// once per build: a second launch reuses the answer, a replaced binary is probed again.</summary>
    [Test]
    public async Task The_version_gate_probes_the_launched_codex_once_per_build() {
        var exe = Apps.CreateExecutable(
            Path.Combine("ChatGPT.app", "Contents", "Resources", "codex-cli", "bin", "codex"), "#!/bin/sh\n");
        var probed = new List<string>();
        var launcher = Launcher(path => { probed.Add(path); return "0.172.0"; });

        var first = launcher.BuildArgs(ReviewerCtx()).Args;
        launcher.BuildArgs(ReviewerCtx());
        File.SetLastWriteTimeUtc(exe, File.GetLastWriteTimeUtc(exe).AddMinutes(1));
        launcher.BuildArgs(ReviewerCtx());

        await Assert.That(probed).IsEquivalentTo([exe, exe]);
        await Assert.That(first.Any(a => a.Contains(".env_vars=", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Is_unavailable_without_the_app() {
        var launcher = Launcher();

        await Assert.That(launcher.CliPath).IsEqualTo(CodexHarness.CliBinary);
        await Assert.That(launcher.IsAvailable()).IsFalse();
    }
}
