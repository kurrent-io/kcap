using Capacitor.App.Services.Mutation;
using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// <summary>Stops the daemon for an app that is about to quit, through the mutation lane and whatever supervises it.
/// The app's own recovery is held off from the request on, and for good once the daemon has stopped: an ensure would
/// start it again under the quit.</summary>
/// <param name="daemonGone">Whether it is proven that no daemon process is left; false when that cannot be told.</param>
public sealed class QuitDaemonStop(DaemonMutationLane lane, IKcapCli cli, string daemonName, Func<bool> daemonGone, TimeProvider time) {
    /// <summary>A manager that had to end the daemon itself can return just before the process is gone.</summary>
    internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);
    static readonly TimeSpan ExitPoll = TimeSpan.FromMilliseconds(200);

    volatile bool _holdsRecovery;

    public bool HoldsRecovery => _holdsRecovery;

    /// <summary>True only once no daemon process is left; false when the stop failed or could not be confirmed.</summary>
    public async Task<bool> StopAsync() {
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
        return stopped;
    }

    async Task<MutationOutcome> StopInLaneAsync(CancellationToken ct) {
        var service = await cli.ServiceStatusAsync(ct).ConfigureAwait(false);
        var state = service is null ? ServiceState.Unknown : ServiceStateClassifier.Parse(service.State);
        // An installed service is stopped even with no process: launchd may be waiting to restart one that crashed.
        if (state is ServiceState.NotInstalled && daemonGone()) return new MutationOutcome.Succeeded();

        var result = await cli.DaemonStopAsync(supervised: state is ServiceState.Running or ServiceState.Installed, ct).ConfigureAwait(false);
        if (result.TimedOut || result.ExitCode != 0) {
            Console.Error.WriteLine($"kcap: the daemon did not stop before the quit (exit {result.ExitCode}): {result.Stderr}");
            return new MutationOutcome.Failed(result.ExitCode, null, RecoverySurface.Attention);
        }

        var deadline = time.GetUtcNow() + ExitWait;
        while (!daemonGone()) {
            if (time.GetUtcNow() >= deadline) return new MutationOutcome.Unconfirmed("still_running");
            await Task.Delay(ExitPoll, time, ct).ConfigureAwait(false);
        }
        return new MutationOutcome.Succeeded();
    }
}
