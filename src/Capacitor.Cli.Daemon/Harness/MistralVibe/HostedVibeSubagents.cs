using System.Diagnostics;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.MistralVibe;

/// <summary>
/// Runs <c>kcap vibe-subagents</c> beside every hosted Vibe session. It starts with the session, not with the first
/// spawn seen over ACP: a Vibe that announces a spawn differently would otherwise lose every subagent silently.
/// </summary>
sealed partial class HostedVibeSubagents(DaemonConfig config, TimeProvider time, ILogger<HostedVibeSubagents> logger) : IHostedSubagents {
    static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);

    /// <summary>The wait once <see cref="MaxQuickExits"/> is reached. It never stops trying, since nothing else would
    /// start the helper again for as long as the agent runs.</summary>
    static readonly TimeSpan SlowRestartDelay = TimeSpan.FromMinutes(5);

    /// <summary>A helper that lived this long was working, so its exit is not a quick one.</summary>
    static readonly TimeSpan Settled = TimeSpan.FromMinutes(1);

    const int MaxQuickExits = 3;

    readonly Lock                                          _gate = new();
    readonly Dictionary<(string Agent, string Session), Run> _runs = [];

    sealed class Run {
        public TaskCompletionSource Ending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task                 Done   { get; set; } = Task.CompletedTask;
    }

    public void Start(string agentId, string vendor, string sessionId, string? model) {
        if (vendor != HarnessId.MistralVibe.VendorId) return;

        lock (_gate) {
            if (_runs.ContainsKey((agentId, sessionId))) return;

            var run = _runs[(agentId, sessionId)] = new();
            run.Done = Task.Run(() => SuperviseAsync(run, agentId, sessionId, model));
        }
    }

    public async Task FinishAgentAsync(string agentId, TimeSpan budget) {
        Run[] runs;

        lock (_gate) {
            var keys = _runs.Keys.Where(k => k.Agent == agentId).ToArray();
            runs = [.. keys.Select(k => _runs[k])];
            foreach (var key in keys) _runs.Remove(key);
        }

        foreach (var run in runs) run.Ending.TrySetResult();

        try {
            await Task.WhenAll(runs.Select(r => r.Done)).WaitAsync(budget, time);
        } catch (TimeoutException) {
            // It carries on, and ends by its own limit.
            LogSlowFinish(agentId);
        }
    }

    async Task SuperviseAsync(Run run, string agentId, string sessionId, string? model) {
        for (var quickExits = 0; !run.Ending.Task.IsCompleted;) {
            var started = time.GetTimestamp();

            try {
                var exitCode = await RunHelperAsync(run, agentId, sessionId, model);
                if (run.Ending.Task.IsCompleted) return;
                LogExited(agentId, exitCode);
            } catch (Exception ex) {
                LogStartFailed(ex, agentId);
            }

            quickExits = time.GetElapsedTime(started) < Settled ? quickExits + 1 : 0;
            if (quickExits == MaxQuickExits) LogKeepsExiting(agentId);

            try { await run.Ending.Task.WaitAsync(quickExits < MaxQuickExits ? RestartDelay : SlowRestartDelay, time); } catch (TimeoutException) { /* time for another try */ }
        }
    }

    async Task<int> RunHelperAsync(Run run, string agentId, string sessionId, string? model) {
        var psi = new ProcessStartInfo(config.KcapCliPath ?? config.CapacitorPath) {
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            Environment            = { [ConfigRoot.ConfigDirEnvVar] = config.ConfigRoot.Directory },
        };

        // The child applies its profile's settings, so it travels by name; a URL would leave it on the active profile.
        if (config.Profiles.Resolution.ProfileName is { Length: > 0 } profile) {
            psi.Environment[ProfileOverrides.ProfileVar] = profile;
            psi.Environment.Remove(ProfileOverrides.UrlVar);
        } else {
            psi.Environment[ProfileOverrides.UrlVar] = config.ServerUrl;
        }

        psi.ArgumentList.Add("vibe-subagents");
        psi.ArgumentList.Add(sessionId);
        if (model is { Length: > 0 }) psi.ArgumentList.Add(model);

        using var process = Process.Start(WindowsLaunchCommand.Apply(psi, config.Binaries)) ?? throw new InvalidOperationException("the process did not start");

        // Not awaited: a watcher the helper started can hold these pipes open past the helper's exit.
        _ = RelayAsync(process.StandardError, line => LogHelper(agentId, line));
        _ = RelayAsync(process.StandardOutput, static _ => { });

        var exited = process.WaitForExitAsync();
        if (await Task.WhenAny(exited, run.Ending.Task) != exited) {
            // Closing the pipe is what tells the helper to finish.
            try { process.StandardInput.Close(); } catch (IOException) { /* it is already gone */ }
            await exited;
        }

        return process.ExitCode;
    }

    static async Task RelayAsync(StreamReader reader, Action<string> take) {
        try {
            while (await reader.ReadLineAsync() is { } line)
                if (line.Length > 0) take(line);
        } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) {
            // The process is gone.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} subagents: {Line}")]
    partial void LogHelper(string agentId, string line);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId}: the process storing its subagents exited with {ExitCode}")]
    partial void LogExited(string agentId, int exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId}: the process storing its subagents could not start")]
    partial void LogStartFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Agent {AgentId}: the process storing its subagents keeps exiting; it is now tried every few minutes")]
    partial void LogKeepsExiting(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId}: its subagents were still being stored when the session ended")]
    partial void LogSlowFinish(string agentId);
}
