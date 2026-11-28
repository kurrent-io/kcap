using System.Collections.Concurrent;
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

    /// <summary>A running probe, kept per working directory until it actually ends, past its deadline too.
    /// <see cref="Skipped"/> is set by a probe it turned away.</summary>
    sealed class Claim {
        public int Skipped;
    }

    static readonly ConcurrentDictionary<string, Claim> InFlight = new(StringComparer.Ordinal);

    /// <summary>The whole probe, binary lookup and spawn included, runs off the caller's thread under one
    /// deadline: a catalog refresh has no outer bound of its own. A start that returns after the deadline is
    /// killed by <see cref="HeadlessProcess"/> on its expired budget. While a probe for the same directory is
    /// still running, even one abandoned at its deadline, another answers null at once, which keeps the
    /// advertised list, so a stuck installation holds one worker however often the catalog refreshes. A
    /// probe that turned one away calls <paramref name="retry"/> when it ends, so the change that prompted
    /// it is still probed.</summary>
    internal static async Task<IReadOnlyList<VendorModelOption>?> RunAsync(
            string vendor, Func<string?> resolveCli, ICliModelList list, string workingDirectory, BinaryProbe binaries,
            TimeProvider time, ILogger logger, CancellationToken ct, TimeSpan? deadline = null, Action? retry = null) {
        ct.ThrowIfCancellationRequested();

        var claim = new Claim();
        if (!InFlight.TryAdd(workingDirectory, claim)) {
            if (InFlight.TryGetValue(workingDirectory, out var running)) Interlocked.Exchange(ref running.Skipped, 1);
            // The running probe may have ended between the two reads, past its own look at the flag.
            if (!InFlight.TryGetValue(workingDirectory, out var current) || !ReferenceEquals(current, running)) retry?.Invoke();
            LogStillRunning(logger, vendor);
            return null;
        }

        var budget  = deadline ?? Deadline;
        var started = time.GetTimestamp();
        var run     = Task.Run(() => RunUnboundedAsync(vendor, resolveCli, list, workingDirectory, binaries, time, logger, budget, started, ct),
            CancellationToken.None);
        _ = run.ContinueWith(_ => {
            InFlight.TryRemove(new KeyValuePair<string, Claim>(workingDirectory, claim));
            if (Volatile.Read(ref claim.Skipped) == 1) retry?.Invoke();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        try {
            return await run.WaitAsync(budget + HeadlessProcess.CleanupLimit, time, ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            Observe(run);
            throw;
        } catch (TimeoutException) {
            Observe(run);
            LogNoAnswer(logger, vendor, budget);
            return null;
        } catch (Exception ex) {
            LogProbeFailed(logger, ex, vendor);
            return null;
        }
    }

    static void Observe(Task task) =>
        task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    static async Task<IReadOnlyList<VendorModelOption>?> RunUnboundedAsync(
            string vendor, Func<string?> resolveCli, ICliModelList list, string workingDirectory, BinaryProbe binaries,
            TimeProvider time, ILogger logger, TimeSpan budget, long started, CancellationToken ct) {
        // Each step can block, and one that returns after the caller gave up must not start the next.
        bool Expired() => ct.IsCancellationRequested || time.GetElapsedTime(started) >= budget;

        ProcessStartInfo psi;
        try {
            if (Expired() || resolveCli() is not { } cliPath || Expired()) return null;

            var arguments = list.ArgumentsFor(cliPath);
            if (Expired()) return null;

            Directory.CreateDirectory(workingDirectory);
            psi = new ProcessStartInfo(cliPath) { WorkingDirectory = workingDirectory };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            psi.Environment["NO_COLOR"] = "1";
            list.PrepareEnvironment(psi.Environment);
            psi = WindowsLaunchCommand.Apply(psi, binaries);
        } catch (Exception ex) {
            LogCouldNotStart(logger, ex, vendor);
            return null;
        }

        var remaining = budget - time.GetElapsedTime(started);
        if (Expired()) return null;

        var stdout   = new StringBuilder();
        var overflow = false;
        var exit = await HeadlessProcess.RunAsync(
            psi, stdin: null,
            line => {
                if (overflow || stdout.Length + line.Length >= OutputCap) overflow = true;
                else stdout.Append(line).Append('\n');
            },
            onStderr: null, remaining, time, message => LogProcess(logger, vendor, message), ct).ConfigureAwait(false);

        if (exit is null) return null;
        if (exit.TimedOut || exit.ExitCode != 0) {
            if (logger.IsEnabled(LogLevel.Information)) LogFailed(logger, vendor, exit.ExitCode, exit.TimedOut, Capped(exit.Stderr));
            return null;
        }
        if (overflow) {
            LogOversized(logger, vendor, OutputCap);
            return null;
        }

        var models = list.Parse(AnsiEscape().Replace(stdout.ToString(), ""));
        if (models is null && logger.IsEnabled(LogLevel.Information)) LogNoModels(logger, vendor, Capped(exit.Stderr));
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe failed")]
    static partial void LogProbeFailed(ILogger logger, Exception ex, string vendor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe skipped: the previous one is still stuck")]
    static partial void LogStillRunning(ILogger logger, string vendor);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: {Message}")]
    static partial void LogProcess(ILogger logger, string vendor, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe: no answer within {Deadline}")]
    static partial void LogNoAnswer(ILogger logger, string vendor, TimeSpan deadline);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: exit {ExitCode}, timed out {TimedOut}; stderr: {Stderr}")]
    static partial void LogFailed(ILogger logger, string vendor, int? exitCode, bool timedOut, string stderr);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Vendor} model list probe: output passed {Cap} characters; no list published")]
    static partial void LogOversized(ILogger logger, string vendor, int cap);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Vendor} model list probe: no models in the output; stderr: {Stderr}")]
    static partial void LogNoModels(ILogger logger, string vendor, string stderr);
}
