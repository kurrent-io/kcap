using System.Runtime.InteropServices;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Harness.MistralVibe;

namespace Capacitor.Cli.Commands.Harness;

/// <summary>
/// <c>kcap vibe-subagents &lt;acpSessionId&gt; [model]</c>: the process a daemon runs beside each Vibe agent it hosts,
/// storing that session's subagents until its stdin closes. The pipe is the tie to the daemon, so the process outlasts
/// no daemon and needs no agent pid, which changes when the daemon reconnects the agent.
/// </summary>
sealed class VibeSubagentsCommand(
        ConfigRoot config, ProfileContext profiles, HarnessRegistry harnesses, ICapacitorHttpClient http, WatcherManager watchers, TimeProvider time) {
    internal const string Verb = "vibe-subagents";

    static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    public async Task<int> Run(string acpSessionId, string? model, TextReader stdin) {
        // It names a directory under Vibe's store, so nothing but an id is taken.
        if (!Guid.TryParse(acpSessionId, out _) || !HookHttp.IsPostable(profiles.Resolution.ServerUrl)) {
            Log($"not started: the session id or the server address is unusable ({acpSessionId})");
            return 1;
        }

        var paths    = harnesses.Of<MistralVibeHarness>().Paths;
        var follower = new MistralVibeSubagentFollower(config, profiles, http, watchers, time,
            Path.Combine(paths.UnifiedDir, acpSessionId), model ?? MistralVibeConfigToml.ConfiguredModel(paths.ConfigToml), Log);

        using var stop = new CancellationTokenSource();

        // A service manager can signal the daemon's whole group, and there is still a last drain to do.
        void End(PosixSignalContext signal) {
            signal.Cancel = true;
            Cancel(stop);
        }

        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, End);
        using var sigint  = PosixSignalRegistration.Create(PosixSignal.SIGINT, End);
        using var sighup  = PosixSignalRegistration.Create(PosixSignal.SIGHUP, End);

        _ = Task.Run(async () => {
            try { while (await stdin.ReadLineAsync() is not null) { } } catch (IOException) { /* the pipe is gone */ }
            Cancel(stop);
        });

        while (!stop.IsCancellationRequested) {
            try {
                await follower.TickAsync(stop.Token);
                await Task.Delay(Tick, time, stop.Token);
            } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
                break;
            }
        }

        await follower.FinishAllAsync();

        return 0;
    }

    static void Cancel(CancellationTokenSource stop) {
        try { stop.Cancel(); } catch (ObjectDisposedException) { /* already finishing */ }
    }

    static void Log(string message) => Console.Error.WriteLine(message);
}
