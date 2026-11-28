using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Headless;
using Capacitor.Cli.Core.Setup;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>Runs a vendor's model-list command (<see cref="ICliModelList"/>) and parses what it prints.
/// Every failure answers null, so the launcher falls through to its other sources.</summary>
internal static partial class CliModelListProbe {
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    const int OutputCap    = 512 * 1024;
    const int StderrLogCap = 512;

    internal static string DirectoryFor(string stateDir, string vendor) => Path.Combine(stateDir, "model-probe", vendor);

    internal static async Task<IReadOnlyList<VendorModelOption>?> RunAsync(
            string vendor, string cliPath, ICliModelList list, string workingDirectory, BinaryProbe binaries,
            TimeProvider time, ILogger logger, CancellationToken ct, TimeSpan? deadline = null) {
        // Resolving a Windows shim and starting the process block, and the daemon's startup ceiling can only
        // bound a task it already holds.
        await Task.Yield();

        ProcessStartInfo psi;
        try {
            Directory.CreateDirectory(workingDirectory);
            psi = new ProcessStartInfo(cliPath) { WorkingDirectory = workingDirectory };
            foreach (var argument in list.Arguments) psi.ArgumentList.Add(argument);
            psi.Environment["NO_COLOR"] = "1";
            list.PrepareEnvironment(psi.Environment);
            psi = WindowsLaunchCommand.Apply(psi, binaries);
        } catch (Exception ex) {
            LogCouldNotStart(logger, ex, vendor);
            return null;
        }

        var stdout = new StringBuilder();
        var exit = await HeadlessProcess.RunAsync(
            psi, stdin: null,
            line => { if (stdout.Length < OutputCap) stdout.Append(line).Append('\n'); },
            onStderr: null, deadline ?? Deadline, time, message => LogProcess(logger, vendor, message), ct).ConfigureAwait(false);

        if (exit is null) return null;
        if (exit.TimedOut || exit.ExitCode != 0) {
            LogFailed(logger, vendor, exit.ExitCode, exit.TimedOut, Capped(exit.Stderr));
            return null;
        }

        var models = list.Parse(AnsiEscape().Replace(stdout.ToString(), ""));
        if (models is null) LogNoModels(logger, vendor, Capped(exit.Stderr));
        return models;
    }

    static string Capped(string stderr) {
        var text = stderr.Trim();
        return text.Length > StderrLogCap ? text[..StderrLogCap] : text;
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscape();

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe could not start")]
    static partial void LogCouldNotStart(ILogger logger, Exception ex, string vendor);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: {Message}")]
    static partial void LogProcess(ILogger logger, string vendor, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: exit {ExitCode}, timed out {TimedOut}; stderr: {Stderr}")]
    static partial void LogFailed(ILogger logger, string vendor, int? exitCode, bool timedOut, string stderr);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: no models in the output; stderr: {Stderr}")]
    static partial void LogNoModels(ILogger logger, string vendor, string stderr);
}
