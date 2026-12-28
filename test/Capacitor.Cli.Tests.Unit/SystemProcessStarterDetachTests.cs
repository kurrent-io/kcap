using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>
/// A detached child leads its own session the moment the start returns. An agent may SIGKILL the
/// hook's whole process group as soon as the hook exits, which is before a child that detaches
/// itself has started running.
/// </summary>
public class SystemProcessStarterDetachTests {
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_detached_child_starts_outside_this_processs_group(bool withStdin) {
        Skip.When(OperatingSystem.IsWindows(), "process groups are a Unix mechanism");

        var psi = new ProcessStartInfo("/bin/sleep", ["30"]) {
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };

        using var child = withStdin ? SystemProcessStarter.Instance.StartDetachedWithStdin(psi) : null;
        var       pid   = child?.Pid ?? SystemProcessStarter.Instance.StartDetached(psi)!.Value;

        try {
            await Assert.That(getpgid(pid)).IsEqualTo(pid);
            await Assert.That(getsid(pid)).IsEqualTo(pid);
        } finally {
            using var process = Process.GetProcessById(pid);
            process.Kill();
        }
    }

    [DllImport("libc")]
    static extern int getpgid(int pid);

    [DllImport("libc")]
    static extern int getsid(int pid);
}
