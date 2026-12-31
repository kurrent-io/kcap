using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>An interactive launch loads the plugin shipped with kcap, so it records even when the user's own
/// plugin settings do not load kcap.</summary>
public class ClaudeLauncherBundledPluginTests {
    [TempHome] public required TempHome Home { get; init; }

    ClaudeLauncher Launcher(string? pluginPath) =>
        new(new DaemonConfig { ClaudePath = "claude", ServerUrl = "", CapacitorPath = "kcap", KcapPluginPath = pluginPath },
            TestHarnesses.Under(Home), NullLogger<ClaudeLauncher>.Instance);

    string Plugin() {
        Home.CreateFile(["plugin", ".claude-plugin", "plugin.json"], """{"name":"kcap"}""");
        return Home.PathTo("plugin");
    }

    LauncherContext Ctx(bool reviewFlow = false) =>
        new(
            AgentId:        "a-1",
            SourceRepoPath: Home.PathTo("repo"),
            Worktree:       new WorktreeInfo(Path: Home.CreateDir("wt").Path, Branch: "wt-branch", SourceRepo: Home.PathTo("repo")),
            Prompt:         "build it",
            Model:          null,
            Effort:         null,
            Tools:          null,
            IsReview:       false,
            IsReviewFlow:   reviewFlow,
            Review:         null,
            ReviewLaunch:   null
        );

    string UserSettings => TestHarnesses.Under(Home).Of<ClaudeHarness>().Paths.UserSettings;

    [Test]
    public async Task An_interactive_launch_loads_the_bundled_plugin() {
        var plugin = Plugin();
        var args   = Launcher(plugin).BuildArgs(Ctx()).Args;

        await Assert.That(args[Array.IndexOf(args, "--plugin-dir") + 1]).IsEqualTo(plugin);
        await Assert.That(Array.IndexOf(args, "--plugin-dir")).IsLessThan(Array.IndexOf(args, "--"));
    }

    /// <summary>No kcap in the user's settings: the bundled plugin still runs the hooks, so the launch waits for them.</summary>
    [Test]
    public async Task Hooks_count_as_wired_without_the_users_plugin_settings() {
        var plugin = Plugin();

        await Assert.That(ClaudePluginInstaller.RunsHooks(UserSettings, Ctx().Worktree.Path)).IsFalse();
        await Assert.That(Launcher(plugin).HooksWired(Ctx())).IsTrue();
    }

    [Test]
    public async Task DisableAllHooks_still_counts_as_unwired() {
        var plugin = Plugin();
        Home.CreateFile(Path.GetRelativePath(Home.Path, UserSettings), """{"disableAllHooks":true}""");

        await Assert.That(Launcher(plugin).HooksWired(Ctx())).IsFalse();
    }

    /// <summary>Claude files the <c>--plugin-dir</c> copy as <c>kcap@inline</c>; turning that id off stops it, so with no
    /// installed copy nothing would fire the SessionStart a wired launch waits for.</summary>
    [Test]
    public async Task Turning_off_the_session_plugin_counts_as_unwired_without_an_installed_copy() {
        var plugin = Plugin();
        Home.CreateFile(Path.GetRelativePath(Home.Path, UserSettings), """{"enabledPlugins":{"kcap@inline":false}}""");

        await Assert.That(Launcher(plugin).HooksWired(Ctx())).IsFalse();
    }

    [Test]
    public async Task A_review_flow_launch_keeps_its_own_plugin_set() {
        var args = Launcher(Plugin()).BuildArgs(Ctx(reviewFlow: true)).Args;

        await Assert.That(args).DoesNotContain("--plugin-dir");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Without_a_shipped_plugin_the_launch_is_unchanged(bool emptyDir) {
        var path = emptyDir ? Home.CreateDir("not-a-plugin").Path : null;
        var launcher = Launcher(path);

        await Assert.That(launcher.BuildArgs(Ctx()).Args).DoesNotContain("--plugin-dir");
        await Assert.That(launcher.HooksWired(Ctx())).IsFalse();
    }
}
