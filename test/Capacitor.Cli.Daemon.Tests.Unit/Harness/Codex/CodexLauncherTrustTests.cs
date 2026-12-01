using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>Codex opens a tree it has not trusted on a trust prompt no hosted launch can answer, so every tree a
/// launch writes in is trusted up front, and a directory the user owns is never written into the config.</summary>
public class CodexLauncherTrustTests {
    [TempHome] public required TempHome Home { get; init; }

    const string CapacitorHooks = """
        {"hooks":{
            "SessionStart":[{"hooks":[{"type":"command","command":"kcap hook --codex"}]}],
            "Stop":[{"hooks":[{"type":"command","command":"kcap hook --codex"}]}],
            "PermissionRequest":[{"hooks":[{"type":"command","command":"kcap hook --codex"}]}]
        }}
        """;

    CodexPaths Paths => new(Home, null);

    CodexLauncher NewLauncher() =>
        new(new DaemonConfig { CodexPath = "codex", CapacitorPath = "/opt/kcap", ServerUrl = "https://t.example", Home = Home },
            TestHarnesses.Under(Home), NullLogger<CodexLauncher>.Instance) {
            ReadInheritedMcpServers = static () => []
        };

    [Test]
    [Arguments(WorkLocation.OwnedWorktree, true)]
    [Arguments(WorkLocation.Shared, true)]
    [Arguments(WorkLocation.BorrowedCwd, false)]
    [Arguments(WorkLocation.InPlace, false)]
    public async Task A_codex_guest_in_a_shared_tree_trusts_it(WorkLocation work, bool trusted) {
        Home.CreateFile([".codex", "hooks.json"], CapacitorHooks);
        var source = Home.CreateDir("repo");
        var tree   = Home.CreateDir("held-tree");

        NewLauncher().Prepare(new LauncherContext(
            AgentId: "guest", SourceRepoPath: source,
            Worktree: WorktreeInfo.Borrowed(tree),
            Prompt: null, Model: null, Effort: null, Tools: null,
            IsReview: false, IsReviewFlow: false, Review: null, ReviewLaunch: null) { Work = work });

        var config = File.Exists(Paths.ConfigToml) ? File.ReadAllText(Paths.ConfigToml) : "";
        await Assert.That(config.Contains($"\"{CodexPaths.NormalizeProjectKey(tree).Replace("\\", "\\\\")}\"")).IsEqualTo(trusted);
    }
}
