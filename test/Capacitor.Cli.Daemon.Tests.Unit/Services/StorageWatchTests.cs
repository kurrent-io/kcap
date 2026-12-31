using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class StorageWatchTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempHome] public required TempHome Home { get; init; }

    static readonly StorageProblem Full = new(StorageProblemKinds.Full, "/data");

    /// <summary>Subscribers are woken when the answer changes, not at every check.</summary>
    [Test]
    public async Task Only_a_change_wakes_status_subscribers() {
        var notifier = new DaemonStatusNotifier();
        StorageProblem? found = null;
        using var watch = TestStorage.Watch(notifier, () => found);

        watch.CheckNow();
        await Assert.That(notifier.Version).IsEqualTo(0);

        found = Full;
        watch.CheckNow();
        watch.CheckNow();
        await Assert.That(watch.Problem).IsEqualTo(Full);
        await Assert.That(notifier.Version).IsEqualTo(1);

        found = null;
        watch.CheckNow();
        await Assert.That(watch.Problem).IsNull();
        await Assert.That(notifier.Version).IsEqualTo(2);
    }

    [Test]
    public async Task It_checks_at_start_and_again_every_interval() {
        var time   = new FakeTimeProvider();
        var checks = new SemaphoreSlim(0);
        using var watch = TestStorage.Watch(new DaemonStatusNotifier(), () => { checks.Release(); return null; }, time);

        await watch.StartAsync(CancellationToken.None);
        await Assert.That(await checks.WaitAsync(TimeSpan.FromSeconds(30))).IsTrue();

        time.Advance(StorageWatch.Interval);
        await Assert.That(await checks.WaitAsync(TimeSpan.FromSeconds(30))).IsTrue();

        await watch.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task The_status_snapshot_carries_the_problem() {
        await using var fx = new OrchestratorFixture(Config, Home, "storage");
        fx.StorageProblem = Full;
        fx.Storage.CheckNow();

        var status = JsonSerializer.Deserialize(fx.StatusIpc.Snapshot(), StatusIpcJsonContext.Default.DaemonStatusDto)!;

        await Assert.That(status.Daemon.Storage).IsEqualTo(Full);
    }
}
