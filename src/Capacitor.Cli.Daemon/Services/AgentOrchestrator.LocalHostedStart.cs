using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Services;

internal partial class AgentOrchestrator {
    /// <summary>How long a local start of a vendor with no terminal waits for the server connection, which a daemon
    /// launched for that start may not have yet.</summary>
    internal TimeSpan LocalStartServerWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>What a launch asked for on the control socket carries past one the server asked for. The socket is its
    /// owner's, so neither the consent policy nor the allowed repositories apply.</summary>
    internal sealed record LocalLaunch(WorkLocation Work) {
        /// <summary>Why the launch failed, which only the waiting terminal is told: the server never heard of the agent.</summary>
        public string? Failure { get; set; }
    }

    /// <summary>Starts a vendor with no terminal from <c>kcap agent start</c> and answers where the agent can be driven from.
    /// The exit frame after the answer ends a client that would otherwise stay attached.</summary>
    async Task StartHostedLocallyAsync(LocalFrame spawn, Stream stream, CancellationToken ct) {
        var (vendor, work, isPrivate, cwd, args, _, _, startTitle, accountId) = FrameCodec.Spawn(spawn);

        if (await LocalHostedStartRefusalAsync(vendor, work, isPrivate, cwd, args, ct) is { } refusal) {
            await FrameCodec.WriteAsync(stream, LocalFrame.Error(refusal), ct);

            return;
        }

        var cmd = new LaunchAgentCommand(
            Guid.NewGuid().ToString("N"), args.Length == 0 ? null : string.Join(' ', args), Model: "", Effort: null,
            RepoPath: cwd, Tools: null, AttachmentIds: null, Vendor: vendor,
            // A derived title is cut from the last argument alone; the launch derives its own from the whole prompt.
            Title: startTitle is { Derived: false } title ? title.Text : null,
            AccountId: accountId,
            StartedByOwner: true);
        var local = new LocalLaunch(work);

        using var launch = TrackCancellableLaunch(cmd.AgentId, cmd.Kind);
        var outcome = await RunCancellableLaunchAsync(
            cmd.AgentId, launch, hold => LaunchAdmittedAsync(cmd, consent: null, hold, cancel: launch.Token, onPublished: a => launch.Published = a, local: local));

        if (outcome?.Kind != CommandOutcomeKind.LaunchExecuted) {
            var reason = outcome is null || local.Failure == LaunchCancelledReason
                ? "it was stopped while starting"
                : local.Failure ?? "it ended as soon as it started; `kcap daemon logs` has the details";
            await FrameCodec.WriteAsync(stream, LocalFrame.Error($"Could not start {vendor}: {reason}"), ct);

            return;
        }

        // A client in raw mode needs the carriage returns.
        var text = $"Started agent {cmd.AgentId}\r\n{vendor} has no terminal here; open it in the dashboard:\r\n"
                 + $"{ServerBase}/agents/{cmd.AgentId}\r\n";
        await FrameCodec.WriteAsync(stream, FrameCodec.Attached(cmd.AgentId, Encoding.UTF8.GetBytes(text)), ct);
        await FrameCodec.WriteAsync(stream, LocalFrame.Exited(0), ct);
    }

    async Task<string?> LocalHostedStartRefusalAsync(
            string vendor, WorkLocation work, bool isPrivate, string cwd, string[] args, CancellationToken ct) {
        if (!_runtimeFactories.TryGetValue(vendor, out var factory)) return $"Unknown vendor: {vendor}. {OfferedVendors()}";
        if (!factory.IsAvailable()) return NotInstalled(vendor);

        if (isPrivate)
            return $"--private is not available for {vendor}: it has no terminal here, and a private agent is not in the dashboard, so nothing could drive it";

        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } flag)
            return $"{vendor} takes no flags here, only a prompt after `--`: there is no {vendor} command line to pass {flag} to";

        if (work != WorkLocation.OwnedWorktree && factory.RequiresOwnedWorktree)
            return $"{vendor} runs only in a worktree of its own: pass --worktree";

        if (!Directory.Exists(cwd)) return $"Directory does not exist: {cwd}";

        if (!await ServerReadyAsync(ct))
            return $"this daemon is not connected to {ServerBase}, and {vendor} can be driven only from its dashboard; check `kcap daemon status`";

        return null;
    }

    string NotInstalled(string vendor) => $"{vendor} is not installed where this daemon can find it. {OfferedVendors()}";

    string OfferedVendors() => $"This daemon offers: {string.Join(", ", DaemonRunner.AdvertisedVendors(_runtimeFactories.Values))}";

    async Task<bool> ServerReadyAsync(CancellationToken ct) {
        var started = _time.GetTimestamp();

        while (!_server.IsReady) {
            if (_time.GetElapsedTime(started) >= LocalStartServerWait) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(250), _time, ct);
        }

        return true;
    }
}
