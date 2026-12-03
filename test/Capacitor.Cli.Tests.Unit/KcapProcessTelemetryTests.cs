using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>
/// A spawned <c>kcap</c> resolves telemetry off, even over a persisted opt-in. Each spawn gets a fresh config
/// directory, so a child left on sends real events under a new device id every time.
/// </summary>
public class KcapProcessTelemetryTests {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [Test]
    public async Task A_spawned_kcap_resolves_telemetry_off() {
        var psi      = KcapProcess.StartInfo(Daemons.Store, Config.Root, "--version");
        var decision = TelemetrySettings.Resolve(new Dictionary<string, string?>(psi.Environment), persisted: true);

        await Assert.That(decision.Enabled).IsFalse();
        await Assert.That(decision.Reason).IsEqualTo("KCAP_TELEMETRY");
    }
}
