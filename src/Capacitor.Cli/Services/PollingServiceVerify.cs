using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Services;

/// <summary>
/// The <c>--verify</c> contract for a supervisor whose <see cref="IServiceManager.Query"/> reports the
/// job's own pid (a Windows Scheduled Task, a systemd user unit): mutate, then prove the service's own
/// daemon answers a hello under the right name, protocol and version before reporting success, and undo
/// the mutation when it does not. Exit codes and tokens are <see cref="VerifyExit"/>'s, so the desktop
/// app classifies the outcome exactly as a launchd one.
///
/// <para>Smaller than the launchd engine because neither supervisor keeps a loaded-but-stale definition
/// to boot out: the registration is replaced outright, and stopping ends the daemon with it.</para>
/// </summary>
sealed class PollingServiceVerify(
        DaemonStore store,
        IServiceManager manager,
        Func<string, int?> validatedDaemonPid,
        Func<string, TimeSpan, Task<HelloProbeResult>> hello,
        TimeProvider time,
        Func<bool>? profileViable = null,
        TimeSpan? forwardBudget = null,
        Func<string, CancellationToken, Task<AdmissionFenceAcquireResult>>? acquireFence = null,
        Func<string, TimeSpan, Task>? endDaemon = null,
        bool endsManualOwner = false,
        TimeSpan? bootBudget = null,
        Func<string, string?>? endNotePath = null) {
    static readonly TimeSpan LockWait     = TimeSpan.FromSeconds(10);
    static readonly TimeSpan FenceWait    = TimeSpan.FromSeconds(3);
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan DefaultKillWait = TimeSpan.FromSeconds(5);

    /// <summary>How long a retirement waits for the old daemon to end its agents, capped at half the forward budget.</summary>
    static readonly TimeSpan EndWait = TimeSpan.FromSeconds(10);

    /// <summary>How long a stopped or ended daemon is given to exit before the operation gives up on it.</summary>
    internal TimeSpan KillWait { get; init; } = DefaultKillWait;

    /// <summary>
    /// How long readiness keeps waiting, in all, for a daemon its unit is still running but that has not
    /// answered yet. The daemon probes every vendor CLI before it binds its socket, which on a cold Windows
    /// profile outlasts the forward budget; ending it then kills a boot that was going to succeed. The
    /// desktop app's timeout for a verified install or start must sit above this plus the lock wait and
    /// rollback.
    /// </summary>
    public static readonly TimeSpan DefaultBootBudget = TimeSpan.FromSeconds(90);

    readonly TimeSpan _forwardBudget = forwardBudget ?? ServiceVerify.DefaultForwardBudget;
    readonly TimeSpan _bootBudget = bootBudget ?? TimeSpan.Zero;

    // The leg the last failed readiness reading stopped at, and how long readiness waited in all.
    string _notReadyLeg = ReadinessLeg.NoAnswer;
    TimeSpan _waited;

    /// <summary>Asks a daemon to end its agents and exit, within the wait it is given</summary>
    readonly Func<string, TimeSpan, Task> _endDaemon = endDaemon ?? (async (name, wait) =>
        await Commands.DaemonShutdownClient.StopAndWaitAsync(store, name, new ShutdownRequestDto("end", "final"), wait, time, CancellationToken.None));

    readonly Func<string, CancellationToken, Task<AdmissionFenceAcquireResult>> _acquireFence =
        acquireFence ?? ((name, ct) => AdmissionFenceClient.AcquireAsync(store, name, FenceWait, time, ct));

    /// <param name="activation">With <c>--activate</c>: the old unit is retired before the new one is
    /// installed, and the pinned profile set active once every owner is confirmed stopped.</param>
    /// <param name="retireProfile">The profile the retired unit must be pinned to; the installed one when null.</param>
    public async Task<int> InstallVerifiedAsync(
            ServiceSpec spec, bool replace, string? expectedVersion, string? retireServiceId = null,
            ProfileActivation? activation = null, string? retireProfile = null) {
        if (activation is not null && !replace)
            throw new ArgumentException("Activation requires replacement.", nameof(activation));
        if (retireProfile is not null && retireServiceId is null)
            throw new ArgumentException("A retired profile requires a retired service.", nameof(retireProfile));

        var id = spec.ServiceId;
        using var txn = await ServiceTxnLock.TryAcquireAsync(store, id, LockWait, time);
        if (txn is null) return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);

        if (profileViable is not null && !profileViable()) return Fail(VerifyExit.Viability, VerifyExit.ViabilityToken);

        if (activation is not null) {
            if (activation.Viability() is { } unviable) return ProfileActivation.Refusal(unviable);
            if (await activation.PrepareAsync() is { } unprepared) return ProfileActivation.Refusal(unprepared);
        }

        // Held until the transaction ends, so nothing reinstalls or restarts the old id before activation.
        var activatesRename = activation is not null && retireServiceId is not null;
        using var retireTxn = activatesRename ? await ServiceTxnLock.TryAcquireAsync(store, retireServiceId!, LockWait, time) : null;
        if (activatesRename && retireTxn is null) return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);

        IAdmissionFenceSession? fence = null;
        var retiredPresent = false;
        if (retireServiceId is not null) {
            var (refused, present, session) = await PrepareRetireAsync(retireServiceId, spec, retireProfile, requireStoppedWithoutUnit: activation is not null);
            if (refused is { } exit) return exit;
            fence = session;
            retiredPresent = present;
            // An activation still confirms the absent unit's label stopped before it writes.
            if (!present && activation is null) retireServiceId = null;
        }

        try {
            return await InstallAfterRetirePreparedAsync(spec, replace, expectedVersion, retireServiceId, retiredPresent, fence, activation);
        } finally {
            if (fence is not null) await fence.DisposeAsync();
        }
    }

    async Task<int> InstallAfterRetirePreparedAsync(
            ServiceSpec spec, bool replace, string? expectedVersion, string? retireServiceId, bool retiredPresent,
            IAdmissionFenceSession? fence, ProfileActivation? activation) {
        var id = spec.ServiceId;

        // A rename never takes over a daemon that already answers to the new name.
        if (retireServiceId is not null && validatedDaemonPid(id) is not null)
            return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);

        // An activation must not leave the previous profile's daemon running once the selection has moved, so
        // its unit goes before anything is written for the new one.
        if (activation is not null && retireServiceId is not null && retiredPresent) {
            // A target the supervisor cannot read is refused while the old unit still stands.
            if (manager.Query(id).Probe == LabelProbe.Unknown) return Unanswered(id);
            if (await RetireAsync(retireServiceId, fence) is { } retireExit) return retireExit;
            if (validatedDaemonPid(id) is not null) return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);
        }

        var pre = manager.Query(id);
        if (pre.Probe == LabelProbe.Unknown) return Unanswered(id);
        if (!replace && (pre.Probe == LabelProbe.Loaded || pre.UnitPresent))
            return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);

        // Read before anything replaces it: a `--replace` over the same id is a take-over of the unit the
        // user already had, and a rollback that deletes what it wrote would leave them with no unit at all.
        // Only a registered unit counts: a wrapper left with no registration behind it is nothing a rollback
        // could lose, since installing over it and uninstalling it again both leave no unit.
        var displaced = replace && pre.Probe == LabelProbe.Loaded ? CaptureUnit(id) : null;

        // A registered unit that was not captured cannot be put back, and the rollback would delete the one the
        // user had: refuse while nothing has been written yet.
        if (displaced is null && replace && manager.RestoresUnits && pre.Probe == LabelProbe.Loaded) {
            Say($"capture: '{id}' is installed and could not be read, so a rollback could not put it back; "
              + $"run `kcap daemon service uninstall --name {id}` and install again");
            return Fail(VerifyExit.UnitUnreadable, VerifyExit.UnitUnreadableToken);
        }

        if (replace && pre.Probe == LabelProbe.Loaded && !await StopConfirmedAsync(id))
            return Fail(VerifyExit.StopUnconfirmed, VerifyExit.StopUnconfirmedToken);

        // A daemon started by hand holds the name with no unit to stop it: left running, the service's own
        // daemon would only be refused the name and the install would time out.
        if (replace && endsManualOwner && pre.Probe != LabelProbe.Loaded && validatedDaemonPid(id) is not null && !await EndManualOwnerAsync(id))
            return Fail(VerifyExit.StopUnconfirmed, VerifyExit.StopUnconfirmedToken);

        if (activation is not null) {
            if (!await StoppedAsync(id) || retireServiceId is not null && !await StoppedAsync(retireServiceId))
                return ProfileActivation.Refusal("activation_owner_alive");
            if (await activation.ActivateAsync() is { } refused) return ProfileActivation.Refusal(refused);
        }

        string? installError;
        try {
            manager.Install(spec, startNow: true, out installError);
        } catch (Exception ex) {
            installError = ex.Message;
        }

        if (installError is not null) {
            Say($"install: {installError}");
            return RollBackInstall(id, displaced, VerifyExit.ReadinessTimeout, VerifyExit.ReadinessTimeoutToken);
        }

        if (!await WaitReadyAsync(id, expectedVersion)) {
            var exit = RollBackInstall(id, displaced, VerifyExit.ReadinessTimeout, VerifyExit.ReadinessTimeoutToken);
            if (exit == VerifyExit.ReadinessTimeout) NoteEnded(id, "install");
            return exit;
        }

        if (retireServiceId is null || !retiredPresent || activation is not null) return VerifyExit.Ok;

        // A manager whose install ended the old daemon has nothing left to fence; under any other, a daemon that
        // is merely absent may be its supervisor's relaunch on the way.
        if (fence is not null && !await fence.CommitAsync(FenceWait, CancellationToken.None)
            && !(manager.InstallEndsReplacedDaemon && validatedDaemonPid(retireServiceId) is null)) {
            await fence.AbortAsync(FenceWait, CancellationToken.None);
            return RetireRefusal("fence_unavailable");
        }

        if (!manager.Uninstall(retireServiceId, out var retireError)) {
            Say($"retire: {retireError}");
            // The old daemon keeps running, so it must not stay fenced; its abort deletes the marker.
            if (fence is not null) await fence.AbortAsync(FenceWait, CancellationToken.None);
            return RetireRefusal("uninstall_failed");
        }

        // Left behind, the marker would fence the next daemon started under the old name.
        if (fence is not null && File.Exists(store.RetiringMarkerPath(retireServiceId))) {
            try { File.Delete(store.RetiringMarkerPath(retireServiceId)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say($"retire: could not remove the retiring marker: {ex.Message}"); }
        }

        return VerifyExit.Ok;
    }

    /// <summary>Commits the old daemon's fence, uninstalls its unit, and waits for it to be confirmed stopped.</summary>
    async Task<int?> RetireAsync(string retireId, IAdmissionFenceSession? fence) {
        if (fence is not null && !await fence.CommitAsync(FenceWait, CancellationToken.None)) {
            await fence.AbortAsync(FenceWait, CancellationToken.None);
            return RetireRefusal("fence_unavailable");
        }

        // An uninstall alone stops the daemon keeping its agents for a successor this unit will never start, so it
        // is asked to end them first. One that does not answer within the wait is left to the uninstall.
        if (fence is not null)
            await _endDaemon(retireId, TimeSpan.FromTicks(Math.Min(EndWait.Ticks, _forwardBudget.Ticks / 2)));

        if (!manager.Uninstall(retireId, out var retireError)) {
            Say($"retire: {retireError}");
            if (fence is not null) await fence.AbortAsync(FenceWait, CancellationToken.None);
            return RetireRefusal("uninstall_failed");
        }

        var deadline = time.GetUtcNow() + _forwardBudget;
        while (!await StoppedAsync(retireId)) {
            if (time.GetUtcNow() >= deadline) return Fail(VerifyExit.StopUnconfirmed, VerifyExit.StopUnconfirmedToken);
            await Task.Delay(PollInterval, time, CancellationToken.None);
        }

        if (fence is not null && File.Exists(store.RetiringMarkerPath(retireId))) {
            try { File.Delete(store.RetiringMarkerPath(retireId)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say($"retire: could not remove the retiring marker: {ex.Message}"); }
        }
        return null;
    }

    /// <summary>No well-formed hello and, read after it, no validated pid: a hung process that still answers is not
    /// stopped, and a daemon that published its pid during the hello wait is not missed.</summary>
    async Task<bool> StoppedAsync(string id) =>
        !(await hello(id, PollInterval * 4)).WellFormed && validatedDaemonPid(id) is null;

    /// <summary>
    /// Proves the task a rename leaves behind is this profile's and, when its daemon runs, takes that
    /// daemon's admission fence, before anything changes. Uninstalling the task kills the daemon, so one
    /// that is busy, or cannot be fenced, is refused; so is an installed task whose wrapper cannot be read.
    /// </summary>
    /// <param name="requireStoppedWithoutUnit">An absent task must also have no daemon answering for it: one
    /// started by hand has no task to retire and would keep running beside the new one.</param>
    async Task<(int? Exit, bool Present, IAdmissionFenceSession? Fence)> PrepareRetireAsync(
            string retireId, ServiceSpec spec, string? retireProfile, bool requireStoppedWithoutUnit) {
        ServiceQuery old;
        try {
            old = manager.Query(retireId);
        } catch (InvalidOperationException ex) {
            Say($"retire: {ex.Message}");
            return (RetireRefusal("unit_unknown"), true, null);
        }

        // Its state says nothing when the supervisor did not answer, so it can be neither fenced nor called stopped.
        if (old.Probe == LabelProbe.Unknown) return (RetireRefusal("unit_unknown"), true, null);
        if (old.Probe != LabelProbe.Loaded && !old.UnitPresent)
            return requireStoppedWithoutUnit && !await StoppedAsync(retireId)
                ? (RetireRefusal("live_owner_without_unit"), false, null)
                : (null, false, null);

        IReadOnlyDictionary<string, string>? retiredEnv;
        try {
            retiredEnv = manager.UnitEnvironment(retireId);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            Say($"retire: {ex.Message}");
            retiredEnv = null;
        }
        if (retiredEnv is null) return (RetireRefusal("unit_unreadable"), true, null);
        if (!PinnedTo(retiredEnv, retireProfile ?? spec.Environment.GetValueOrDefault(Core.Config.ProfileOverrides.ProfileVar))) return (RetireRefusal("foreign_profile"), true, null);

        if (old.State != ServiceState.Running) return (null, true, null);
        if (old.JobPid is not { } jobPid) return (RetireRefusal("fence_unavailable"), true, null);

        var acquired = await _acquireFence(retireId, CancellationToken.None);
        switch (acquired.Outcome) {
            case AdmissionFenceOutcome.Busy:        return (RetireRefusal("agents_active"), true, null);
            case AdmissionFenceOutcome.Unsupported: return (RetireRefusal("fence_unsupported"), true, null);
            case AdmissionFenceOutcome.Acquired:
                // The socket must answer for the process the uninstall will kill.
                if (acquired.Session!.Pid == jobPid) return (null, true, acquired.Session);
                await acquired.Session.DisposeAsync();
                return (RetireRefusal("fence_unavailable"), true, null);
            default:
                return (RetireRefusal("fence_unavailable"), true, null);
        }
    }

    public async Task<int> StartVerifiedAsync(string id) {
        using var txn = await ServiceTxnLock.TryAcquireAsync(store, id, LockWait, time);
        if (txn is null) return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);

        var probe = manager.Query(id).Probe;
        if (probe == LabelProbe.Unknown) return Unanswered(id);
        if (probe != LabelProbe.Loaded) {
            Say($"Service '{id}' is not installed.");
            return 1;
        }

        if (await IsReadyAsync(id, expectedVersion: null)) return VerifyExit.Ok;

        if (!manager.Start(id, out var error)) {
            Say($"start: {error}");
            return Fail(VerifyExit.ReadinessTimeout, VerifyExit.ReadinessTimeoutToken);
        }

        if (await WaitReadyAsync(id, expectedVersion: null)) return VerifyExit.Ok;

        if (manager.Stop(id, out _)) NoteEnded(id, "start");
        return Fail(VerifyExit.ReadinessTimeout, VerifyExit.ReadinessTimeoutToken);
    }

    async Task<bool> WaitReadyAsync(string id, string? expectedVersion) {
        var started = time.GetUtcNow();
        while (true) {
            if (await IsReadyAsync(id, expectedVersion)) return true;
            _waited = time.GetUtcNow() - started;
            if (_waited >= _forwardBudget && (_waited >= _bootBudget || !StillStarting(id))) {
                Say($"readiness_leg={_notReadyLeg}");
                return false;
            }
            await Task.Delay(PollInterval, time, CancellationToken.None);
        }
    }

    // Nothing has answered while the daemon is still there: it is booting, or its supervisor is relaunching
    // it. The supervisor's own state is the weaker of the two readings — a task whose action runs a wrapper
    // reports Stopped while the wrapper is between relaunches — so a live validated pid counts too. A daemon
    // that answers wrongly is up, so it gets no extra time.
    bool StillStarting(string id) {
        if (_notReadyLeg != ReadinessLeg.NoAnswer) return false;
        try {
            return manager.Query(id).State == ServiceState.Running || validatedDaemonPid(id) is not null;
        } catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    // Hello and the pid are read separately, so one reading can join a hello from one daemon to the pid
    // of its replacement. As the launchd engine does, a second reading must name the same pid.
    async Task<bool> IsReadyAsync(string id, string? expectedVersion) {
        if (await ReadyPidAsync(id, expectedVersion) is not { } pid) return false;
        var again = await ReadyPidAsync(id, expectedVersion);
        if (again == pid) return true;
        if (again is not null) _notReadyLeg = ReadinessLeg.NotTaskOwned;
        return false;
    }

    // The same four legs the launchd engine requires: a well-formed hello, from this name, on the
    // current protocol and expected version, and from the daemon the task itself runs.
    async Task<int?> ReadyPidAsync(string id, string? expectedVersion) {
        var h = await hello(id, PollInterval * 4);
        if (!h.WellFormed) return NotReady(ReadinessLeg.NoAnswer);
        if (h.DaemonName != id || h.ProtocolVersion != HelloProtocol.CurrentVersion) return NotReady(ReadinessLeg.WrongDaemon);
        if (expectedVersion is not null && h.DaemonVersion != expectedVersion) return NotReady(ReadinessLeg.WrongVersion);

        var jobPid = manager.Query(id).JobPid;
        return jobPid is not null && jobPid == validatedDaemonPid(id) ? jobPid : NotReady(ReadinessLeg.NotTaskOwned);
    }

    int? NotReady(string leg) {
        _notReadyLeg = leg;
        return null;
    }

    /// <summary>
    /// Appends, beside the daemon's own output, why this verify ended it. Ended from outside, the daemon
    /// writes nothing more, so without this line its log stops mid-boot with no reason.
    /// </summary>
    void NoteEnded(string id, string verb) {
        if (endNotePath?.Invoke(id) is not { } path) return;
        var line = $"{time.GetLocalNow().DateTime:yyyy-MM-dd HH:mm:ss.fff} [verify] `kcap daemon service {verb} --verify` "
                 + $"ended this daemon after {(int)_waited.TotalSeconds}s: {ReadinessLeg.Describe(_notReadyLeg)}{Environment.NewLine}";
        try {
            File.AppendAllText(path, line);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Say($"could not record why the daemon was ended in {path}: {ex.Message}");
        }
    }

    async Task<bool> StopConfirmedAsync(string id) {
        if (!manager.Stop(id, out var error)) Say($"stop: {error}");
        var deadline = time.GetUtcNow() + KillWait;
        while (validatedDaemonPid(id) is not null) {
            if (time.GetUtcNow() >= deadline) return false;
            await Task.Delay(PollInterval, time, CancellationToken.None);
        }
        return true;
    }

    async Task<bool> EndManualOwnerAsync(string id) {
        await _endDaemon(id, KillWait);
        var deadline = time.GetUtcNow() + KillWait;
        while (validatedDaemonPid(id) is not null) {
            if (time.GetUtcNow() >= deadline) return false;
            await Task.Delay(PollInterval, time, CancellationToken.None);
        }
        return true;
    }

    /// <summary>
    /// Undoes the install: the unit it displaced goes back, stopped, and otherwise what it wrote is removed.
    /// The sentence naming which arrives before the coded token, so the line reads as an outcome and not only
    /// as a reason code; a restore that fails is the one outcome that means the machine is not as it was.
    /// </summary>
    int RollBackInstall(string id, IUnitCapture? displaced, int reasonExit, string reasonToken) {
        if (displaced is not null) {
            // A put-back that throws is a restore that reported nothing: the coded token and the state the
            // machine is left in still have to reach the caller.
            string? restoreError;
            bool restored;
            try {
                restored = manager.PutBackUnit(id, displaced, out restoreError);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                (restored, restoreError) = (false, ex.Message);
            }

            if (!restored) {
                Say($"The service unit this install replaced could not be put back: {restoreError}");
                return Fail(VerifyExit.RestoreVerification, VerifyExit.RestoreVerificationToken);
            }

            Say($"{manager.Describe()} '{id}' is back as it was before this run, its daemon stopped; the daemon this install started never answered.");
            return Fail(reasonExit, reasonToken);
        }

        if (!manager.Uninstall(id, out var error)) {
            Say($"uninstall: {error}");
            return Fail(VerifyExit.RestoreVerification, VerifyExit.RestoreVerificationToken);
        }
        Say($"{manager.Describe()} '{id}' is removed again; the daemon this install started never answered.");
        return Fail(reasonExit, reasonToken);
    }

    /// <summary>A unit a rollback can put back. A manager that cannot read one, or a query that fails, means
    /// the rollback removes what it wrote, as before.</summary>
    IUnitCapture? CaptureUnit(string id) {
        try {
            return manager.CaptureUnit(id);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            Say($"capture: {ex.Message}");
            return null;
        }
    }

    static bool PinnedTo(IReadOnlyDictionary<string, string> retired, string? profile) =>
        !string.IsNullOrEmpty(profile)
     && retired.TryGetValue(Core.Config.ProfileOverrides.ProfileVar, out var pinned) && string.Equals(pinned, profile, StringComparison.Ordinal);

    static int RetireRefusal(string reason) {
        Say($"retire_reason={reason}");
        return Fail(VerifyExit.RetireRefused, VerifyExit.RetireRefusedToken);
    }

    // Nothing is known about the unit, so neither installing over it nor starting it is safe to attempt.
    int Unanswered(string id) {
        Say($"query: {manager.Describe()} did not report the state of '{id}'");
        return Fail(VerifyExit.Contended, VerifyExit.ContendedToken);
    }

    static int Fail(int exit, string token) {
        Say(token);
        return exit;
    }

    // Closed-stdio tolerant, like the launchd engine: the app reads these lines, and a broken pipe on
    // one must not turn a settled outcome into a crash.
    static void Say(string line) {
        try { Console.Error.WriteLine(line); } catch (IOException) { }
    }
}
