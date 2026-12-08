using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>Only the watcher leaves a Windows job that would kill it with the hook; every other detached
/// child stays inside the agent's containment.</summary>
public class ProcessWatcherSpawnerTests {
    const string Sid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempDir] public required TempDir Tmp { get; init; }

    ProfileContext Usable => field ??= Resolutions.At("https://kcap.test", Config.Root);

    [Test]
    public async Task The_watcher_asks_to_outlive_the_hooks_job() {
        var starter = FakeProcessStarter.Refusing();
        var spawner = new ProcessWatcherSpawner(Config.Root, Usable, WatcherPaths.FromEnvironment(Config.Root), starter, TimeProvider.System);

        await spawner.SpawnAsync(new WatcherSpawnRequest(Sid, Tmp.PathTo("t.jsonl"), AgentId: null, Vendor: "grok", ParentPid: Environment.ProcessId) {
            Stderr = TextWriter.Null,
        });

        await Assert.That(starter.Starts).IsEqualTo(1);
        await Assert.That(starter.OutlivesJob).IsTrue();
    }

    [Test]
    public async Task A_title_generator_stays_in_the_hooks_job() {
        var starter = FakeProcessStarter.Refusing();
        var manager = new WatcherManager(Config.Root, Usable, new FixedCapacitorHttpClient(), starter,
            WatcherPaths.FromEnvironment(Config.Root), new FakeWatcherSpawner(), TimeProvider.System);

        manager.SpawnTitleGenerator(Sid, "grok", Tmp.PathTo("t.jsonl"), TextWriter.Null);

        await Assert.That(starter.Starts).IsEqualTo(1);
        await Assert.That(starter.OutlivesJob).IsFalse();
    }
}
