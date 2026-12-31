using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class ExperimentalSettingsWatcherTests {
    // Starting an FSEvents stream has been measured at several seconds on macOS, and on a loaded host the refresh's
    // timer and continuation wait as long for a pool thread: the bound only catches a refresh that never comes.
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [Test]
    public async Task Startup_detects_MXC_only_changes_on_Windows() {
        var config = new DaemonConfig {
            ConfigRoot = Config.Root,
            Profiles = new ProfileContext(new(null, "default", null, null), new ProfileConfig()),
        };
        var store = new ExperimentalSettingsStore(Config.Root);
        await store.SetAsync("default", ExperimentalFeatures.CodexMxc.Id, true, CancellationToken.None);
        await Assert.That(ExperimentalSettingsWatcher.SavedDiffers(config)).IsEqualTo(OperatingSystem.IsWindows());
        config.CodexResolution = config.CodexResolution with { MxcEnabled = OperatingSystem.IsWindows() };
        await Assert.That(ExperimentalSettingsWatcher.SavedDiffers(config)).IsFalse();
        await store.SetAsync("default", ExperimentalFeatures.CodexMxc.Id, false, CancellationToken.None);
        await Assert.That(ExperimentalSettingsWatcher.SavedDiffers(config)).IsEqualTo(OperatingSystem.IsWindows());
    }

    [Test]
    public async Task Watcher_triggers_refresh_on_store_write() {
        var root      = Config.Root;
        var refreshed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = ExperimentalSettingsWatcher.ForTest(
            new ExperimentalSettingsStore(root).Path, reason => refreshed.TrySetResult(reason), TimeProvider.System);
        await watcher.StartAsync(CancellationToken.None);
        await watcher.Watching.WaitAsync(Bound);

        await new ExperimentalSettingsStore(root).SetAsync("default", ExperimentalFeatures.CodexAppServer.Id, true, CancellationToken.None);

        await Assert.That(await refreshed.Task.WaitAsync(Bound)).IsEqualTo("experimental settings changed");
        await watcher.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Watcher_refreshes_at_start_when_the_saved_switch_moved_before_it_watched() {
        var refreshed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = ExperimentalSettingsWatcher.ForTest(
            new ExperimentalSettingsStore(Config.Root).Path, reason => refreshed.TrySetResult(reason), TimeProvider.System,
            savedDiffersFromCommitted: () => true);

        await watcher.StartAsync(CancellationToken.None);
        await watcher.Watching.WaitAsync(Bound);

        await Assert.That(await refreshed.Task.WaitAsync(Bound)).IsEqualTo("experimental settings changed");
        await watcher.StopAsync(CancellationToken.None);
    }
}
