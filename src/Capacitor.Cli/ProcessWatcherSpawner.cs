using System.Diagnostics;
using System.Globalization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness.Copilot;

namespace Capacitor.Cli;

/// <summary>Launches the watcher as a real detached child of this process.</summary>
public sealed class ProcessWatcherSpawner(
        ConfigRoot config, ProfileContext profiles, WatcherPaths paths, IProcessStarter starter, TimeProvider time)
    : IWatcherSpawner {
    // The one URL this process resolved. The request carries no server: a watcher aimed at a
    // different one than the hook that asked for it would stream a session nothing here can see.
    string? Url => profiles.Resolution.ServerUrl;

    public async Task SpawnAsync(WatcherSpawnRequest request) {
        var (key, transcriptPath, agentId, sessionIdOverride, cwd, skipTitle, vendor, requestedParentPid) = request;

        // Defence in depth: ShouldSpawnAfter already refuses for an unusable URL, but a caller that
        // bypassed it would otherwise write a PID file asserting capture that cannot happen — a
        // watcher streams to SignalR and can never connect here.
        if (!HookHttp.IsPostable(Url)) {
            await (request.Stderr ?? Console.Error).WriteLineAsync(
                UnusableUrlDiagnostic.Build(profiles.Resolution.Source, Url, $"watcher not started for {key}"));
            return;
        }

        try {
            var watcherDir = paths.Directory;
            Directory.CreateDirectory(watcherDir);

            var kcapPath = Environment.ProcessPath ?? "kcap";
            // The long-lived agent, not getppid(): hooks run under a transient executor that dies when the hook
            // returns, and following it either ends the session or arms nothing.
            // Copilot's follows only a process named as Copilot's, and a VS Code Local session's follows VS Code: it
            // fires no sessionEnd, so VS Code quitting is its end. A Kiro Crew chat's follows Crew's gateway.
            var parentPid     = requestedParentPid
                             ?? (vendor == "kiro"                                   ? ProcessHelpers.GetKiroHostPid(allowFallback: true)
                                 : vendor != "copilot"                                  ? ProcessHelpers.GetCodingAgentPid(vendor)
                                 : CopilotPaths.IsVsCodeLocalTranscript(transcriptPath) ? ProcessHelpers.GetVsCodeHostPid()
                                 :                                                        ProcessHelpers.GetCopilotHostPid());
            var arguments     = BuildSpawnArgs(key, transcriptPath, agentId, sessionIdOverride, cwd, skipTitle, parentPid, vendor);

            // One argument each, so the runtime quotes them for the platform: a Windows path ending in a backslash would
            // otherwise escape its closing quote and swallow every flag after it.
            var psi = new ProcessStartInfo(kcapPath, arguments) {
                RedirectStandardOutput = true,
                RedirectStandardInput  = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                Environment = { [ConfigRoot.ConfigDirEnvVar] = config.Directory }
            };
            ChildProfile.Apply(psi, profiles);

            // An empty value reads as unset, so a watcher following no known run carries none of this one's.
            if (request.RunsAs is { } run) {
                psi.Environment[HostedAgent.AgentIdVar]     = run.AgentId ?? "";
                psi.Environment[HostedAgent.DaemonEpochVar] = run.DaemonEpoch ?? "";
            }

            // The watcher outlives the hook that spawns it, so it must carry none of the
            // agent's handles with it — an inherited hook-stdout pipe would stay open for the
            // watcher's whole lifetime and the agent's read would never reach EOF. For the same
            // reason it leaves a job that kills its members when the hook ends, as Grok's does.
            if (starter.StartDetached(psi, outliveJob: true) is not { } pid) {
                await (request.Stderr ?? Console.Error).WriteLineAsync($"Failed to spawn watcher for {key}");

                return;
            }

            // Line 2 is this incarnation's start-identity token (daemon pid-file layout) so
            // KillWatcher can tell the spawned watcher apart from a later recycle of its pid.
            var token = ProcessStartToken.ForPid(pid);
            await File.WriteAllTextAsync(
                paths.PidFile(key), token is null ? pid.ToString() : $"{pid}\n{token}");

            // This instance's start time, so a later staleness probe knows whether it is still
            // within the startup grace window. Written here rather than by the watcher itself, so
            // it exists even if the child never gets far enough to touch its own heartbeat.
            try {
                WatcherHeartbeat.Touch(paths.StartedFile(key), time.GetUtcNow());
            } catch {
                /* best-effort — a missing marker just means IsWatcherAlive treats "now" as startupAt */
            }
        } catch (Exception ex) {
            await (request.Stderr ?? Console.Error).WriteLineAsync($"Failed to spawn watcher for {key}: {ex.Message}");
        }
    }

    internal static IReadOnlyList<string> BuildSpawnArgs(
            string  key,
            string  transcriptPath,
            string? agentId,
            string? sessionIdOverride,
            string? cwd,
            bool    skipTitle,
            int?    parentPid,
            string  vendor
        ) {
        List<string> arguments = agentId is not null
            ? ["watch", sessionIdOverride ?? key, transcriptPath, "--agent-id", agentId]
            : ["watch", key, transcriptPath];

        if (cwd is not null) arguments.AddRange(["--cwd", cwd]);
        if (skipTitle) arguments.Add("--skip-title");
        if (parentPid is { } ppid and > 1) arguments.AddRange(["--parent-pid", ppid.ToString(CultureInfo.InvariantCulture)]);

        arguments.AddRange(["--vendor", vendor]);

        return arguments;
    }
}
