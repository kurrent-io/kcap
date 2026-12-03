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
        try {
            using var process = Process.Start(new ProcessStartInfo(command, ["--help"]) {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (process is null) return null;

            // Both pipes drain while waiting: a child blocked on a full one never exits.
            var output = process.StandardOutput.ReadToEndAsync();
            var error  = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Bound)) {
                ProcessTree.Kill(process);
                return null;
            }

            return process.ExitCode == 0 && Task.WaitAll([output, error], TimeSpan.FromSeconds(1)) ? output.Result + error.Result : null;
        } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or AggregateException) {
            return null;
        }
    }
}
