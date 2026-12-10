using Capacitor.Cli.Commands;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>Setup's check for a daemon already under the default name never holds the daemon step: a probe
/// that stalls or fails reads as absent, which offers this machine's name.</summary>
public class SetupDaemonProbeTests {
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task A_probe_that_answers_is_believed() =>
        await Assert.That(await SetupCommand.BoundedProbeAsync(() => true, Timeout, TimeProvider.System)).IsTrue();

    [Test]
    public async Task A_probe_that_throws_reads_as_absent() =>
        await Assert.That(await SetupCommand.BoundedProbeAsync(() => throw new InvalidOperationException("schtasks"), Timeout, TimeProvider.System)).IsFalse();

    [Test]
    public async Task A_stalled_probe_reads_as_absent_once_the_timeout_passes() {
        var time    = new FakeTimeProvider();
        using var release = new ManualResetEventSlim();

        var probe = SetupCommand.BoundedProbeAsync(() => { release.Wait(); return true; }, Timeout, time);
        time.Advance(Timeout);

        await Assert.That(await probe).IsFalse();
        release.Set();
    }
}
