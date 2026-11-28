using System.Diagnostics;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>Runs a vendor's model-list command (<see cref="ICliModelList"/>) and parses what it prints.
/// Every failure answers null, so the launcher falls through to its other sources.</summary>
internal static partial class CliModelListProbe {
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);

    const int OutputCap    = 512 * 1024;
    const int StderrLogCap = 512;

    internal static string DirectoryFor(string stateDir, string vendor) => Path.Combine(stateDir, "model-probe", vendor);

    internal static async Task<IReadOnlyList<VendorModelOption>?> RunAsync(
            string vendor, string cliPath, ICliModelList list, string workingDirectory, BinaryProbe binaries,
            TimeProvider time, ILogger logger, CancellationToken ct, TimeSpan? deadline = null) {
        Process? process;
        try {
            Directory.CreateDirectory(workingDirectory);
            var psi = new ProcessStartInfo(cliPath) {
                WorkingDirectory       = workingDirectory,
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };
            foreach (var argument in list.Arguments) psi.ArgumentList.Add(argument);
            psi.Environment["NO_COLOR"] = "1";
            foreach (var name in list.UnsetVariables) psi.Environment.Remove(name);
            process = Process.Start(WindowsLaunchCommand.Apply(psi, binaries));
        } catch (Exception ex) {
            LogCouldNotStart(logger, ex, vendor);
            return null;
        }
        if (process is null) return null;

        using (process) {
            // A command that asks for input reads end-of-file instead of waiting out the deadline.
            try { process.StandardInput.Close(); } catch (IOException) { }

            using var stop   = new CancellationTokenSource();
            var stdout       = ProcessPipeDrain.Start(process.StandardOutput, OutputCap, stop.Token);
            var stderr       = ProcessPipeDrain.Start(process.StandardError, OutputCap, stop.Token);
            using var budget = new CancellationTokenSource(deadline ?? Deadline, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

            try {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                ProcessTree.Kill(process);
                stop.Cancel();
                await WaitForDrainsAsync(stdout, stderr, time).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                LogNoAnswer(logger, vendor, deadline ?? Deadline);
                return null;
            }

            // A descendant that inherited the pipes can hold them open past the command's own exit.
            if (!await WaitForDrainsAsync(stdout, stderr, time).ConfigureAwait(false)) {
                ProcessTree.Kill(process);
                stop.Cancel();
                await WaitForDrainsAsync(stdout, stderr, time).ConfigureAwait(false);
            }

            if (process.ExitCode != 0) {
                LogFailed(logger, vendor, process.ExitCode, Capped(stderr));
                return null;
            }

            var models = list.Parse(AnsiEscape().Replace(Result(stdout), ""));
            if (models is null) LogNoModels(logger, vendor, Capped(stderr));
            return models;
        }
    }

    static async Task<bool> WaitForDrainsAsync(Task<string> stdout, Task<string> stderr, TimeProvider time) {
        try {
            await Task.WhenAll(stdout, stderr).WaitAsync(DrainGrace, time).ConfigureAwait(false);
            return true;
        } catch (TimeoutException) {
            return false;
        }
    }

    static string Result(Task<string> drain) => drain.IsCompletedSuccessfully ? drain.Result : "";

    static string Capped(Task<string> drain) {
        var text = Result(drain).Trim();
        return text.Length > StderrLogCap ? text[..StderrLogCap] : text;
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscape();

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe could not start")]
    static partial void LogCouldNotStart(ILogger logger, Exception ex, string vendor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe: no answer within {Deadline}")]
    static partial void LogNoAnswer(ILogger logger, string vendor, TimeSpan deadline);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: exit {ExitCode}; stderr: {Stderr}")]
    static partial void LogFailed(ILogger logger, string vendor, int exitCode, string stderr);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: no models in the output; stderr: {Stderr}")]
    static partial void LogNoModels(ILogger logger, string vendor, string stderr);
}
