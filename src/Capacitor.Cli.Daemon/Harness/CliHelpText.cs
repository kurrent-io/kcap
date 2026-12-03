using System.ComponentModel;
using System.Diagnostics;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Harness;

/// <summary>A vendor CLI's own <c>--help</c> output, the one way to know a flag the installed build takes before passing
/// it: an unknown flag fails the launch.</summary>
internal static class CliHelpText {
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>Null when the binary cannot be run, exits non-zero or outlasts the bound.</summary>
    public static string? Read(string command) {
        Process? process;
        try {
            process = Process.Start(new ProcessStartInfo(command, ["--help"]) {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
        } catch (Win32Exception) {
            return null; // not a binary this host can start
        }
        if (process is null) return null;

        using (process) {
            // Both pipes drain while waiting: a child blocked on a full one never exits.
            var output = process.StandardOutput.ReadToEndAsync();
            var error  = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Bound)) {
                ProcessTree.Kill(process);
                return null;
            }

            var drained = Task.WhenAll(output, error);
            return process.ExitCode == 0 && ((IAsyncResult)drained).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(1)) && drained.IsCompletedSuccessfully
                ? output.Result + error.Result
                : null;
        }
    }
}
