using Capacitor.App.Services.Mutation;
using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// <summary>Stops the daemon for an app that is about to quit, through the mutation lane and whatever supervises it.
/// The app's own recovery is held off from the request on, and for good once the daemon has stopped: an ensure would
/// start it again under the quit.</summary>
public sealed class QuitDaemonStop(
        DaemonMutationLane lane, IKcapCli cli, string daemonName, Func<DaemonPresence> presence, AgentResumeCheck agents,
        TimeProvider time) {
    /// <summary>The daemon's own teardown takes up to about 18 s, and can still be running when the stop returns.</summary>
    internal TimeSpan ExitWait { get; init; } = TimeSpan.FromSeconds(30);
    static readonly TimeSpan ExitPoll = TimeSpan.FromMilliseconds(200);

    volatile bool _holdsRecovery;

    public bool HoldsRecovery => _holdsRecovery;

    public async Task<QuitStopResult> StopAsync() {
        _holdsRecovery = true;
        var stopped = false;
        try {
            var request = new MutationRequest(MutationVerb.StopForQuit, "", "", daemonName, RequestId: Guid.NewGuid().ToString("N"));
            // Not cancellable: abandoning a stop halfway would leave the daemon in an unknown state.
            var outcome = await lane.RunExclusiveAsync(request, StopInLaneAsync, CancellationToken.None).ConfigureAwait(false);
            stopped = outcome is MutationOutcome.Succeeded;
        } catch (OperationCanceledException) {
            // The lane was disposed: the app is already quitting.
        } finally {
            _holdsRecovery = stopped;
        }
        return stopped ? new QuitStopResult(true, agents.AfterStop()) : QuitStopResult.Failed;
    }

    async Task<MutationOutcome> StopInLaneAsync(CancellationToken ct) {
        var service = await cli.ServiceStatusAsync(ct).ConfigureAwait(false);
        var state = service is null ? ServiceState.Unknown : ServiceStateClassifier.Parse(service.State);
        // Read before the stop, which removes the pid file this learns the process from.
        var before = presence();
        agents.BeforeStop();
        // An installed service is stopped even with no process: launchd may be waiting to restart one that crashed.
        if (state is not ServiceState.NotInstalled || before is DaemonPresence.MayBeRunning) {
            var result = await cli.DaemonStopAsync(supervised: state is ServiceState.Running or ServiceState.Installed, ct).ConfigureAwait(false);
            if (result.TimedOut || result.ExitCode != 0) {
                Console.Error.WriteLine($"kcap: the daemon did not stop before the quit (exit {result.ExitCode}): {result.Stderr}");
                return new MutationOutcome.Failed(result.ExitCode, null, RecoverySurface.Attention);
            }
        }

        var deadline = time.GetUtcNow() + ExitWait;
        while (presence() is not DaemonPresence.Gone) {
            if (time.GetUtcNow() >= deadline) return new MutationOutcome.Unconfirmed("still_running");
            await Task.Delay(ExitPoll, time, ct).ConfigureAwait(false);
        }
        return new MutationOutcome.Succeeded();
    }
}
