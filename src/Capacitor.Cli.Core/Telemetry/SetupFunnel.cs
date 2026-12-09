using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// The setup funnel of <c>kcap setup</c>, <c>kcap login</c> and the desktop wizard. Every event flushes at once,
/// because the people it measures quit setup and never run kcap again, except the two outcomes inside workspace
/// creation: they cannot be reached by walking away, and an eager flush would block inside Spectre prompts and
/// live displays.
/// </summary>
public sealed class SetupFunnel(CliTelemetry telemetry, TimeProvider time) {
    readonly object _gate = new();
    long? _setupStartedAt;
    long? _signinStartedAt;
    SigninProvider _signinProvider;
    long? _workspaceRequestedAt;

    /// <summary>The desktop wizard opened.</summary>
    public void Started() => Start(new SetupStartedEvent(null, null, null));

    public void Started(bool hasExistingProfile, bool serverUrlProvided, bool noPrompt) =>
        Start(new SetupStartedEvent(hasExistingProfile, serverUrlProvided, noPrompt));

    public void StepViewed(SetupStep step, StepEntry entry, StepDirection direction) =>
        telemetry.CaptureNow(new SetupStepViewedEvent(step, entry, direction));

    public void EditionOffered() => telemetry.CaptureNow(new SetupEditionOfferedEvent());

    public void EditionChosen(SetupEditionChoice edition) => telemetry.CaptureNow(new SetupEditionChosenEvent(edition));

    public void LocalInstallFinished(
            EventResult result, LocalInstallPlan? plan, LocalInstallErrorKind? errorKind, bool locked, int attempt,
            TimeSpan duration) =>
        telemetry.CaptureNow(new SetupLocalInstallFinishedEvent(
            result, plan, errorKind, locked, attempt, DurationBuckets.From(duration)));

    public void SigninStarted(SigninMode mode, SigninProvider provider) {
        lock (_gate) {
            _signinStartedAt = time.GetTimestamp();
            _signinProvider  = provider;
        }
        telemetry.CaptureNow(new SetupSigninStartedEvent(mode, provider));
    }

    /// <summary>A sign-in has started and nothing has reported how it ended.</summary>
    public bool SigninPending {
        get {
            lock (_gate) return _signinStartedAt is not null;
        }
    }

    /// <summary>The provider of the sign-in still open, or null when none is.</summary>
    public SigninProvider? OpenSigninProvider {
        get {
            lock (_gate) return _signinStartedAt is null ? null : _signinProvider;
        }
    }

    /// <summary>Ends the open sign-in; only the first call after a start sends anything.</summary>
    /// <param name="hasWorkspace">Null when sign-in worked but listing the account's workspaces failed.</param>
    public void SigninFinished(EventResult result, SigninProvider provider, SigninErrorKind? errorKind, bool? hasWorkspace) {
        if (Since(ref _signinStartedAt) is { } duration)
            telemetry.CaptureNow(new SetupSigninFinishedEvent(result, provider, errorKind, hasWorkspace, duration));
    }

    public void WorkspaceOffered() => telemetry.CaptureNow(new SetupWorkspaceOfferedEvent());

    public void WorkspaceAnswered(WorkspaceChoice choice) {
        if (choice == WorkspaceChoice.Create) lock (_gate) _workspaceRequestedAt = time.GetTimestamp();
        telemetry.CaptureNow(new SetupWorkspaceAnsweredEvent(choice));
    }

    /// <summary>Queued for the exit flush rather than sent at once; see the class summary.</summary>
    public void WorkspaceFinished(EventResult result, WorkspaceErrorKind? errorKind) =>
        telemetry.Capture(new SetupWorkspaceFinishedEvent(result, errorKind, Since(ref _workspaceRequestedAt)));

    public void DaemonFinished(EventResult result, bool alreadyRunning, DaemonErrorKind? errorKind) =>
        telemetry.CaptureNow(new SetupDaemonFinishedEvent(result, alreadyRunning, errorKind));

    /// <summary>The run that <see cref="Started()"/> opened ended. Only the first call after a start sends anything.</summary>
    /// <param name="agentsConfigured">A count, never vendor names.</param>
    public void Finished(EventResult result, TelemetryEdition edition, SetupStep? step, int agentsConfigured) {
        if (Close() is { } duration)
            telemetry.CaptureNow(new SetupFinishedEvent(result, edition, step, agentsConfigured, duration));
    }

    /// <summary>
    /// The process is exiting with a run still open: an interrupt ends <c>kcap setup</c> through
    /// <see cref="Environment.Exit"/>, which runs no <c>finally</c>. Queued for the exit flush that follows.
    /// </summary>
    public void Interrupted(int exitCode) {
        // A sign-in still open at a clean exit or an interrupt is one the user walked away from; any other exit failed it.
        var walkedAway = exitCode is 0 or 130;
        SigninProvider provider;
        DurationBucket? signin;
        lock (_gate) {
            provider = _signinProvider;
            signin   = Since(ref _signinStartedAt);
        }
        if (signin is { } waited)
            telemetry.Capture(walkedAway
                ? new SetupSigninFinishedEvent(EventResult.Cancelled, provider, null, null, waited)
                : new SetupSigninFinishedEvent(EventResult.Error, provider, SigninErrorKind.Failed, null, waited));

        if (Close() is { } duration)
            telemetry.Capture(new SetupFinishedEvent(
                exitCode == 130 ? EventResult.Cancelled : EventResult.Error, null, null, 0, duration));
    }

    void Start(SetupStartedEvent e) {
        lock (_gate) _setupStartedAt = time.GetTimestamp();
        telemetry.CaptureNow(e);
    }

    DurationBucket? Close() {
        lock (_gate) {
            if (_setupStartedAt is not { } started) return null;

            _setupStartedAt = null;
            return DurationBuckets.From(time.GetElapsedTime(started));
        }
    }

    DurationBucket? Since(ref long? startedAt) {
        lock (_gate) {
            if (startedAt is not { } started) return null;

            startedAt = null;
            return DurationBuckets.From(time.GetElapsedTime(started));
        }
    }
}
