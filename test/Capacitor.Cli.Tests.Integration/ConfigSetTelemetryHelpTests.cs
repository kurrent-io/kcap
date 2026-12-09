using System.Diagnostics;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>Asking for help on <c>kcap config set telemetry</c> prints help and saves no choice, though the toggle is
/// otherwise saved before the command dispatches.</summary>
[ParallelLimiter<SubprocessLimit>]
public class ConfigSetTelemetryHelpTests {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }

    [Test]
    [Arguments("--help")]
    [Arguments("-h")]
    public async Task Help_on_a_telemetry_toggle_saves_no_choice(string help) {
        TelemetryState.SetEnabled(false, Config.Root);

        using var proc = Process.Start(KcapProcess.StartInfo(Daemons.Store, Config.Root, "config", "set", "telemetry", "on", help))!;
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        try {
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        } finally {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        await Task.WhenAll(stdout, stderr);

        await Assert.That(proc.ExitCode).IsEqualTo(0);
        await Assert.That(TelemetryState.PersistedEnabled(Config.Root)).IsFalse();
    }
}
