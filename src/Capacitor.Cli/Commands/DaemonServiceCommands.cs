using System.Globalization;
using System.Net.Sockets;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Install;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Services;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Commands;

/// <summary>
/// The <c>kcap daemon service</c> verbs. The OS service manager and the service id are fixed for a
/// whole invocation — <see cref="DispatchAsync"/> resolves both once — so they are state here rather
/// than two arguments threaded through every verb.
/// </summary>
sealed class DaemonServiceCommands(
        DaemonStore store, ConfigRoot root, ProfileContext profiles, IServiceManager manager, string id,
        UserHome home, TimeProvider time) {
    /// <summary>Resolves the OS service manager and the service id once, then runs one verb.</summary>
    public static async Task<int> DispatchAsync(
            DaemonStore store, ConfigRoot root, ProfileContext profiles, UserHome home, TimeProvider time,
            TokenStore? tokens, string[] args) {
        if (args.Length == 0) return Usage();

        var action  = args[0];
        var rest    = args[1..];
        var noStart = rest.Contains("--no-start");
        var system  = rest.Contains("--system");

        if (system && action is not ("install" or "uninstall")) return Usage();
        if (system && !OperatingSystem.IsWindows()) {
            await Console.Error.WriteLineAsync("--system installs the Windows service; it does nothing on this OS.");
            return 1;
        }

        var serviceId = DaemonStore.Sanitize(DaemonNameResolver.Resolve(rest, profiles.DaemonName));
        var serverMoveFailed = false;

        // Elevated first, so the install below already finds the service and enrolls with it. The elevated step
        // changes the machine's service, so a hosted caller is refused ahead of it.
        if (system && action == "install" && OperatingSystem.IsWindows()) {
            // The elevated step changes the machine, so an activation that would be refused is refused first.
            if (ActivationRefusal(rest) is { } refusal) {
                foreach (var line in refusal) await Console.Error.WriteLineAsync(line);
                return 1;
            }
            if (rest.Contains("--activate") && await ActivationPreparedAsync(root, profiles, tokens, serviceId, rest) is { } unprepared)
                return unprepared;

            var enrolled = new RegistryServiceEnrollmentStore().Read()?.Name;
            // A malformed --retire names no target here; the install below refuses it
            if (await RefuseHostedCallerAsync(HostsCallerOf(store), serviceId, ParseRetire(rest).Id, enrolled, rest)) return 1;

            var elevated = WindowsServiceElevation.Run("install");
            if (elevated != 0) return await ElevationFailedAsync(elevated, "install");

            // The daemon still moves when the server did not come back; the exit says the server did not.
            var moved = await LocalEdition.LocalServerMigration.ToServiceAsync(Core.LocalEdition.LocalRoot.FromEnvironment(home), home, time, Console.Out.WriteLine);
            await ReportServerMoveAsync(moved);
            serverMoveFailed = moved is { Failed: true };
        }

        IServiceManager manager;
        try {
            manager = ServiceManagerFactory.ForCurrentOs(root, home, time, store: store);
        } catch (PlatformNotSupportedException ex) {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }

        var verbs = new DaemonServiceCommands(store, root, profiles, manager, serviceId, home, time) {
            MigrateLegacy = tokens is null ? null : owner => tokens.MigrateLegacyAsync(owner),
        };

        // An update of the service binary: when the daemon is already enrolled as asked, the elevated step was the
        // whole job. A changed profile or agent cap goes through the install below, which re-enrolls, and so does an
        // activation, whose job is the selection as much as the unit.
        if (system && action == "install" && !rest.Contains("--activate") && manager is WindowsServiceManager windows && EnrolledAsAsked(windows)) {
            await Console.Out.WriteLineAsync($"kcap-service is current; '{serviceId}' is already enrolled with it.");
            return serverMoveFailed ? 1 : 0;
        }

        bool EnrolledAsAsked(WindowsServiceManager windows) {
            try {
                return windows.Query(serviceId) is { Probe: LabelProbe.Loaded, UnitPresent: true }
                    && windows.EnrolledAs(serviceId,
                        DaemonCommands.ExtractFlagValue(rest, "--profile") ?? profiles.Resolution.ProfileName,
                        DaemonCommands.ExtractFlagValue(rest, "--max-agents"));
            } catch (ArgumentException) {
                return false;
            }
        }

        var exit = action switch {
            "install"   => await verbs.Install(rest, startNow: !noStart),
            "uninstall" when system && OperatingSystem.IsWindows() => await verbs.UninstallSystem(rest),
            "uninstall" => UnderArg(rest) switch {
                null    => await verbs.Uninstall(),
                ""      => Usage(),
                var dir => await verbs.UninstallUnder(dir),
            },
            "start"     => await verbs.Start(rest),
            "stop"      => await verbs.Stop(rest),
            "ensure"    => await verbs.Ensure(rest),
            "status"    => rest.Contains("--json") ? await verbs.StatusJson() : await verbs.Status(),
            "refresh"   => await verbs.Refresh(force: rest.Contains("--force")),
            "repoint"   => DirectoryArg(rest, "--from") switch {
                null or "" => Usage(),
                var dir    => await verbs.RepointFrom(dir),
            },
            _           => Usage(),
        };

        return exit == 0 && serverMoveFailed ? 1 : exit;
    }

    /// <summary>A server that did not come back after its move goes to standard error.</summary>
    static async Task ReportServerMoveAsync(LocalEdition.LocalServerMove? moved) {
        if (moved is null) return;

        await (moved.Failed ? Console.Error : Console.Out).WriteLineAsync(moved.Message);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static async Task<int> ElevationFailedAsync(int exit, string verb) {
        await Console.Error.WriteLineAsync(exit == WindowsServiceElevation.DeclinedExit
            ? "The administrator prompt was declined; the Windows service was not changed."
            : $"kcap-service {verb} failed (exit {exit}); the Windows service was not changed.");
        return exit;
    }

    /// <summary>Moves this user's local server and daemon back to their Scheduled Tasks, then removes the machine's
    /// service behind the UAC prompt. Both move first, so a declined prompt leaves them on their tasks rather than
    /// with no supervisor. The service's other users keep their daemons running, unsupervised, until they install again</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal async Task<int> UninstallSystem(string[] args) {
        if (manager is WindowsServiceManager { Enrollment.Name: var enrolled } && (HostsCaller ?? HostsCallerOf(store))(enrolled)) {
            await Console.Error.WriteLineAsync(HostedCaller.Refusal(enrolled, $"`kcap daemon service uninstall {string.Join(' ', args)}`"));
            return 1;
        }

        // Before anything else: the service is not removed from under a server it still runs.
        LocalEdition.LocalServerMove? moved;
        try {
            moved = await LocalEdition.LocalServerMigration.ToTaskAsync(home, time, Console.Out.WriteLine);
        } catch (Exception ex) when (ex is Core.LocalEdition.LocalLifecycleException or IOException or UnauthorizedAccessException) {
            await Console.Error.WriteLineAsync($"The local server could not be moved off kcap-service: {ex.Message}. The Windows service was not changed.");
            return 1;
        }

        // A server that did not come back is under its task already, so the service still goes.
        await ReportServerMoveAsync(moved);

        if (manager is WindowsServiceManager windows) {
            var exit = await MoveDaemonToTaskAsync(windows);
            if (exit != 0) return exit;
        }
        var elevated = WindowsServiceElevation.Run("uninstall");
        if (elevated != 0) return await ElevationFailedAsync(elevated, "uninstall");
        await Console.Out.WriteLineAsync("The Windows service kcap-service is uninstalled.");
        return moved is { Failed: true } ? 1 : 0;
    }

    /// <summary>Gives the daemon kcap-service runs for this user back its Scheduled Task, written as <see cref="Install"/>
    /// writes one, with the enrollment's profile and agent cap. 0 when nothing is enrolled</summary>
    internal async Task<int> MoveDaemonToTaskAsync(WindowsServiceManager windows) {
        if (windows.Enrollment is not { } enrollment) return 0;
        var name = enrollment.Name;

        using var txn = await ServiceTxnLock.TryAcquireAsync(store, name, Wait(TimeSpan.FromSeconds(10)), time);
        if (txn is null) return await RefuseContendedAsync(name, "The Windows service was not changed.");

        var daemonPath = File.Exists(enrollment.DaemonPath) ? enrollment.DaemonPath : UnitIdentity.ResolveDaemonBinary();
        if (daemonPath is null) {
            await Console.Error.WriteLineAsync(DaemonCommands.DaemonNotFoundMessage());
            return 1;
        }

        var cap  = enrollment.MaxAgents is { } n and >= 0 ? n.ToString(CultureInfo.InvariantCulture) : null;
        var spec = new ServiceSpec(name, daemonPath, root.Path($"daemon-{name}.log"), CaptureUnitEnvironment(name, enrollment.Profile), ExtraArgs(cap));

        if (!windows.MoveToTask(spec, out var started, out var error)) {
            await Console.Error.WriteLineAsync($"The daemon '{name}' could not be moved off kcap-service: {error}. The Windows service was not changed.");
            return 1;
        }

        var moved = $"Moved the daemon '{name}' from kcap-service to a Scheduled Task";
        var start = $"`kcap daemon service start --name {name}`";
        await Console.Out.WriteLineAsync(started ? $"{moved}, which runs it while you are signed in."
            : error is null ? $"{moved}; it stays stopped until your next sign-in or {start}."
            : $"{moved}, but it did not start ({error}); it starts at your next sign-in, or run {start}.");
        return 0;
    }

    /// <summary>The environment a unit for <paramref name="serviceId"/> carries: the shell's, with the profile pinned</summary>
    Dictionary<string, string> CaptureUnitEnvironment(string serviceId, string? profileName) =>
        new(ServiceEnvironment.Capture(profileName, root, home)) {
            ["KCAP_DAEMON_SUPERVISED"] = serviceId,   // name-specific; daemon honors it only when == its sanitized --name
        };

    /// <summary>
    /// Runs the ensure ladder for the browser flow, or <b>null on a platform with no service
    /// manager</b> — the caller renders that as its own refusal rather than as a failed transaction.
    /// </summary>
    /// <param name="previousName">The daemon name the profile carried before this run saved its own; its
    /// service, when installed, is retired in the same transaction as the install.</param>
    internal static async Task<FlowEnsure?> FlowEnsureAsync(
            ConfigRoot root, ProfileContext profiles, UserHome home, TimeProvider time, string? previousName = null) {
        DaemonServiceCommands verbs;

        try {
            verbs = ForFlow(root, profiles, home, time);
        } catch (PlatformNotSupportedException) {
            return null;
        }

        return await verbs.EvaluateFlowEnsureAsync(profiles.Resolution.ProfileName, previousName);
    }

    /// <summary>
    /// Gives the flow's service unit the search path this process sees when a harness CLI is found on it
    /// but not on the unit's, so the daemon finds what setup just found. Null when nothing needed it or the
    /// platform has no service manager this can rewrite.
    /// </summary>
    internal static async Task<PathRefresh?> FlowRefreshPathAsync(
            ConfigRoot root, ProfileContext profiles, UserHome home, TimeProvider time, HarnessRegistry harnesses) {
        DaemonServiceCommands verbs;

        try {
            verbs = ForFlow(root, profiles, home, time);
        } catch (PlatformNotSupportedException) {
            return null;
        }

        return await verbs.RefreshStalePathAsync(harnesses);
    }

    /// <summary>Held from reading the unit's PATH to the last write, so a concurrent install's unit is never
    /// merged into or restored over.</summary>
    async Task<PathRefresh?> RefreshStalePathAsync(HarnessRegistry harnesses) {
        using var txn = await ServiceTxnLock.TryAcquireAsync(store, id, Wait(ForcedLockWait), time);
        if (txn is null) return new(UnitRefresh.Contended);

        if (manager.UnitEnvironment(id) is not { } env) return null;

        var path = ServicePath.Refreshed(env.GetValueOrDefault("PATH"), Environment.GetEnvironmentVariable("PATH"), harnesses);

        return path is null ? null : await RefreshPathAsync(path) with { Reinstall = $"kcap daemon service install --replace --verify{SystemFlag}" };
    }

    /// <summary>launchd reads a plist only when the job loads, so the rewrite takes a reload that keeps the
    /// daemon's agents for it to resume; systemd and kcap-service read the environment at the next start, which
    /// the daemon is asked for once idle; a Scheduled Task's wrapper is read only when the task starts.</summary>
    async Task<PathRefresh> RefreshPathAsync(string path) {
        switch (manager) {
            case LaunchdServiceManager launchd: {
                var started = time.GetTimestamp();
                try {
                    var outcome = launchd.RefreshUnit(
                        id, () => Proceeds(StopForReload(id, "now", whenIdle: true)), () => RefreshDeadline - time.GetElapsedTime(started),
                        out var error, amend: plist => LaunchdUnit.WithEnvironmentValue(plist, "PATH", path));
                    return new(outcome, error);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                    return new(UnitRefresh.Failed, ex.Message);
                }
            }
            case SystemdServiceManager systemd:
                try {
                    if (systemd.SetEnvironment(id, "PATH", path) is not { } previous) return new(UnitRefresh.Current);
                    switch (await RequestRestartAsync("when-idle")) {
                        case "restarting": return new(UnitRefresh.Reloaded);
                        case "queued":     return new(UnitRefresh.NotLoaded);
                    }
                    if (manager.Query(id).State != ServiceState.Running) return new(UnitRefresh.NotLoaded);

                    // A running daemon that took no restart keeps the old PATH; the unit must say so too, or
                    // the next run reads the rewrite as applied.
                    systemd.RestoreUnit(id, previous);
                    return new(UnitRefresh.Deferred);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                    return new(UnitRefresh.Failed, ex.Message);
                }
            case WindowsServiceManager windows:
                try {
                    if (windows.SetEnvironment(id, "PATH", path) is not { } previous) return new(UnitRefresh.Current);
                    switch (await RequestRestartAsync("when-idle")) {
                        case "restarting": return new(UnitRefresh.Reloaded);
                        case "queued":     return new(UnitRefresh.NotLoaded);
                    }
                    if (manager.Query(id).State != ServiceState.Running) return new(UnitRefresh.NotLoaded);

                    windows.RestoreEnvironment(id, previous);
                    return new(UnitRefresh.Deferred);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                    return new(UnitRefresh.Failed, ex.Message);
                }
            case WindowsScheduledTaskServiceManager tasks:
                try {
                    var outcome = tasks.SetEnvironment(id, "PATH", path, () => Proceeds(StopForReload(id, "now", whenIdle: true)), out var error);
                    return new(outcome, error);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                    return new(UnitRefresh.Failed, ex.Message);
                }
            default:
                return new(UnitRefresh.UnitUnsupported);
        }
    }

    async Task<string?> RequestRestartAsync(string mode) {
        try {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
            return await DaemonRestartClient.RequestAsync(store, id, mode, cts.Token) is { Type: FrameType.RestartAck } reply ? reply.Text : null;
        } catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) {
            return null;
        }
    }

    Task<FlowEnsure> EvaluateFlowEnsureAsync(string? profileName, string? previousName) =>
        RetiringEnsureAsync(id, previousName, manager.Query,
            async retire => (await EvaluateEnsureAsync(profileName, retire)).Result);

    /// <summary>
    /// The ensure ladder for <paramref name="id"/>, retiring the service <paramref name="previousName"/>
    /// left installed when the platform's verify engine can. Only an installed unit is a candidate: a
    /// daemon started by hand has none, and the engine refuses one pinned to another profile.
    ///
    /// <para>A refused or contended retire changed nothing, so the ladder runs again without it: the name
    /// setup saved still gets its daemon. The old service is reported as left installed only once the new
    /// one is up; before that it is the only daemon the machine has.</para>
    /// </summary>
    internal static async Task<FlowEnsure> RetiringEnsureAsync(
            string id, string? previousName, Func<string, ServiceQuery> query,
            Func<string?, Task<ServiceEnsureJson>> ensure) {
        var previous = string.IsNullOrWhiteSpace(previousName) ? null : DaemonStore.Sanitize(previousName);

        if (previous is null || previous == id || !HasUnit(query(previous))) return new(await ensure(null));

        var result = await ensure(previous);
        if (result.Reason is "verify_retire_refused" or "verify_contended") result = await ensure(null);

        var after = query(previous);

        return HasUnit(after) ? (FlowEnsure.IsUp(result) ? new(result, LeftInstalled: previous) : new(result))
            : after.Probe == LabelProbe.Absent ? new(result, Retired: previous)
            : new(result);

        static bool HasUnit(ServiceQuery q) => q.Probe == LabelProbe.Loaded || q.UnitPresent;
    }

    /// <summary>The flow's own resolution of the manager and the service id. The id is the name setup
    /// just saved, ahead of <c>KCAP_DAEMON_NAME</c>: setup chose it to be free, and an environment name
    /// it moved off would install a second service under the held one.</summary>
    static DaemonServiceCommands ForFlow(
            ConfigRoot root, ProfileContext profiles, UserHome home, TimeProvider time) {
        var store = DaemonStore.FromEnvironment();
        return new(store, root, profiles, ServiceManagerFactory.ForCurrentOs(root, home, time, store: store),
            DaemonStore.Sanitize(profiles.DaemonName ?? DaemonNameResolver.Resolve([])), home, time);
    }

    /// <summary>
    /// The <c>ExtraArgs</c> baked into a service unit, from the raw <c>--max-agents</c> flag value.
    ///
    /// <para>Validated here rather than only escaped at the unit writers. This is the ONLY caller-supplied
    /// entry in <c>ExtraArgs</c>, it arrives unparsed off the command line, and it is persisted into a file
    /// the OS executes at every logon — so a value that is not the integer the flag documents has no
    /// legitimate reading, and accepting one turns a typo into a durable startup artifact. Review raised the
    /// sink; this is the matching narrowing at the source, so the two are independent.</para>
    /// </summary>
    internal static List<string> ExtraArgs(string? maxAgentsFlag) {
        if (maxAgentsFlag is null) return [];

        if (!int.TryParse(maxAgentsFlag, out var maxAgents) || maxAgents < 0)
            throw new ArgumentException($"--max-agents must be 0 (unlimited) or a positive integer (got '{maxAgentsFlag}').");

        return ["--max-agents", maxAgents.ToString()];
    }

    /// <summary>
    /// The capacity a service unit bakes in: the flag when one is given, else the pinned profile's own
    /// <c>daemon.max_agents</c>. The app installs or replaces the unit without the flag, so a unit left at the
    /// daemon's default makes Settings report the profile's number beside the daemon's own — the reset the
    /// take-over disclosure warns about.
    /// </summary>
    internal List<string> UnitCapacity(string[] args, string? profileName) =>
        ExtraArgs(DaemonCommands.ExtractFlagValue(args, "--max-agents") ?? PinnedMaxAgents(profileName));

    /// <summary>A profile's <c>daemon.max_agents</c> as the unit's flag value, or null when it sets none — the
    /// daemon's own default then stands, so a later change of that default reaches this unit too.</summary>
    string? PinnedMaxAgents(string? profileName) {
        if (string.IsNullOrEmpty(profileName) || !ConfigMutator.TryLoadEffective(root, out var current)) return null;

        return current.Profiles.TryGetValue(profileName, out var profile) && profile.Daemon?.MaxAgents is { } max
            ? max.ToString()
            : null;
    }

    /// <summary>Above <see cref="LaunchdServiceManager.ReloadBudget"/> and short of the refresh step's own
    /// timeout, so the last reload it starts can finish.</summary>
    static readonly TimeSpan RefreshDeadline = TimeSpan.FromSeconds(85);

    /// <summary>Stops a running daemon for a reload. Test seam; production uses the control socket.</summary>
    internal Func<string, ReloadStop>? ReloadStopper { get; init; }

    /// <summary>Whether the daemon of a service id hosts this process. Test seam; production asks <see cref="HostedCaller"/>.</summary>
    internal Func<string, bool>? HostsCaller { get; init; }

    /// <summary>This install's daemon binary. Test seam; production resolves the one shipped beside this CLI.</summary>
    internal Func<string?>? DaemonBinary { get; init; }

    /// <summary>Moves a profile's legacy credential into its own file; <c>--activate</c> is refused without one.</summary>
    internal Func<string, Task>? MigrateLegacy { get; init; }

    /// <summary>Replaces each verb's own bounded wait for a service lock held elsewhere; null keeps them.</summary>
    internal TimeSpan? LockWait { get; init; }

    TimeSpan Wait(TimeSpan own) => LockWait ?? own;

    static Func<string, bool> HostsCallerOf(DaemonStore store) => serviceId => HostedCaller.HostedBy(store, serviceId);

    /// <summary>Refuses an install whose service <paramref name="id"/>, retired daemon or displaced enrollment hosts
    /// this process, naming the command to run elsewhere: replacing that daemon would end this command with it.</summary>
    /// <param name="enrolledId">This user's <c>kcap-service</c> enrollment. The service holds one per user and stops
    /// the daemon of the one an install replaces.</param>
    static async Task<bool> RefuseHostedCallerAsync(
            Func<string, bool> hostsCaller, string id, string? retireId, string? enrolledId, string[] args) {
        if (HostedTarget(hostsCaller, id, retireId, enrolledId) is not { } host) return false;

        List<string> words = ["kcap", "daemon", "service", "install", .. args];
        if (!args.Contains("--name")) words.AddRange(["--name", id]);
        await Console.Error.WriteLineAsync(HostedCaller.Refusal(host, $"`{string.Join(' ', words)}`"));

        return true;
    }

    /// <summary>The first of the targets an install stops whose daemon hosts this process, or null</summary>
    static string? HostedTarget(Func<string, bool> hostsCaller, string id, string? retireId, string? enrolledId) =>
        new[] { id, retireId, enrolledId }.FirstOrDefault(target => target is not null && hostsCaller(target));

    /// <summary>This user's <c>kcap-service</c> enrollment, which an install under another name replaces; null off Windows</summary>
    string? EnrolledServiceId() => manager is WindowsServiceManager && manager.ListInstalled() is [var first, ..] ? first : null;

    /// <summary>The sanitized <c>--retire</c> target, or the refusal for a malformed one</summary>
    internal static (string? Id, string? Error) ParseRetire(string[] args) {
        string? retire;
        try {
            retire = DaemonCommands.ExtractFlagValue(args, "--retire");
        } catch (ArgumentException ex) {
            return (null, ex.Message);
        }
        if (retire is null) return (null, null);

        // Sanitize maps a blank or all-invalid value to "daemon", the fallback name that usually shares the
        // profile: a raw value that is not itself a spelling of "daemon" is a typo aimed at the wrong target.
        var retireId = DaemonStore.Sanitize(retire);
        return retireId == "daemon" && !string.Equals(retire.Trim(), "daemon", StringComparison.OrdinalIgnoreCase)
            ? (null, $"--retire value '{retire}' is not a service id.")
            : (retireId, null);
    }

    static readonly TimeSpan ForcedLockWait = TimeSpan.FromSeconds(10);

    internal static string RefreshToken(UnitRefresh outcome) => outcome switch {
        UnitRefresh.Reloaded        => "reloaded",
        UnitRefresh.Current         => "current",
        UnitRefresh.NotLoaded       => "not_loaded",
        UnitRefresh.Deferred        => "deferred",
        UnitRefresh.Contended       => "contended",
        UnitRefresh.Unverified      => "unverified",
        UnitRefresh.UnitMissing     => "unit_missing",
        UnitRefresh.UnitUnreadable  => "unit_unreadable",
        UnitRefresh.UnitUnsupported => "unit_unsupported",
        _                           => "failed",
    };

    internal static int ForcedExitCode(UnitRefresh outcome) => outcome is UnitRefresh.Reloaded or UnitRefresh.Current ? 0 : 1;

    static string ForceHint(string serviceId) =>
        $"To apply it now, run `kcap daemon service refresh --name {serviceId} --force`.";

    /// <summary>
    /// Brings every installed unit up to the one this version writes, and moves a unit pinned to a script
    /// install's version directory onto its stable <c>current</c> path so the daemon follows updates. A
    /// launchd reload stops the daemon with its agents kept for the reloaded one to resume, and is left for
    /// a later run when the daemon does not accept the stop; a systemd daemon picks the new path up on its next start.
    /// </summary>
    internal async Task<int> Refresh(bool force = false, Func<string, string>? stabilize = null) {
        stabilize ??= InstallPaths.Stabilize;

        if (force && manager is not LaunchdServiceManager) {
            await Console.Error.WriteLineAsync("refresh_outcome=unsupported");
            await Console.Error.WriteLineAsync($"Daemon '{id}': --force reloads a launchd service; this platform's units are refreshed without it.");
            return 1;
        }

        if (manager is SystemdServiceManager systemd) {
            var unwritten = 0;

            foreach (var serviceId in systemd.ListInstalled()) {
                try {
                    if (systemd.Repoint(serviceId, stabilize))
                        await Console.Out.WriteLineAsync($"Daemon '{serviceId}': now runs the current kcap version on its next start.");
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                    await Console.Error.WriteLineAsync($"Daemon '{serviceId}': could not update its unit ({ex.Message}).");
                    unwritten++;
                }
            }

            return unwritten == 0 ? 0 : 1;
        }

        if (manager is WindowsScheduledTaskServiceManager tasks) return await RefreshWindowsAsync(tasks);

        if (manager is not LaunchdServiceManager launchd) return 0;
        return force ? await RefreshForcedAsync(launchd, stabilize) : await RefreshAllAsync(launchd, stabilize);
    }

    /// <summary>
    /// The unattended pass over this user's Scheduled Tasks: a wrapper naming a daemon path this install no
    /// longer ships is repointed at the one it does. An update that moved the layout leaves the task running
    /// a path that is gone — and looping on it, since the wrapper relaunches a failed daemon — and nothing
    /// else reads that wrapper again. A task running another install's daemon is that install's, and stays.
    /// A deferral is not a failure: it exits 3, as the repoint verb reports one, so the run that retries it
    /// is still the next one.
    /// </summary>
    async Task<int> RefreshWindowsAsync(WindowsScheduledTaskServiceManager tasks) {
        // A listing that does not answer is not an absence of tasks: reporting 0 there makes the app drop its
        // pending marker, and a task naming the removed binary then never gets repaired.
        if (tasks.TryListInstalled() is not { } units) {
            await Console.Error.WriteLineAsync($"Could not list the installed services ({tasks.Describe()}); nothing was refreshed.");
            return 1;
        }

        if (units.Count == 0) return 0;

        var daemonPath = (DaemonBinary ?? UnitIdentity.ResolveDaemonBinary)();
        if (daemonPath is null) {
            await Console.Error.WriteLineAsync(DaemonCommands.DaemonNotFoundMessage());
            return 1;
        }

        var install  = InstallDirectory(daemonPath);
        var (failed, deferred) = (0, 0);

        // Under this install's own directory, with the file an update removed: another install's task is that
        // install's, and one whose daemon is still there needs nothing.
        bool Stale(string? binary) =>
            binary is not null && !File.Exists(binary) && IsUnder(binary, install, ignoreCase: true);

        foreach (var unit in units) {
            try {
                var stalePath = tasks.Status(unit).BinaryPath;
                if (!Stale(stalePath)) continue;

                using var txn = await ServiceTxnLock.TryAcquireAsync(store, unit, TimeSpan.Zero, time);
                if (txn is null) {
                    // A deferral, not a pass: a run that reports 0 makes the app drop its pending marker, and this
                    // task may still name the binary the update removed.
                    await Console.Error.WriteLineAsync($"Daemon '{unit}' is busy with another service operation, so it still runs {stalePath}, which this update removed; the next refresh repoints it.");
                    deferred++;
                    continue;
                }

                // Read again under the lock: an install that held it may have repointed the task at a binary of
                // its own, which a rewrite here would take back.
                if (tasks.Status(unit).BinaryPath is not { } binary || !Stale(binary)) continue;

                var outcome = tasks.RepointDaemon(unit, daemonPath, () => Proceeds(StopForReload(unit, "now", whenIdle: true)), out var error);
                switch (outcome) {
                    case UnitRefresh.Reloaded:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': now runs {daemonPath}; it restarted and resumes its agents.");
                        break;
                    case UnitRefresh.NotLoaded or UnitRefresh.Current:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': runs {daemonPath} from its next start.");
                        break;
                    case UnitRefresh.Deferred:
                        await Console.Error.WriteLineAsync($"Daemon '{unit}' is busy, so it still runs {binary}, which this update removed; the next refresh repoints it.");
                        deferred++;
                        break;
                    default:
                        await Console.Error.WriteLineAsync($"Daemon '{unit}': could not be repointed ({error ?? RefreshToken(outcome)}).");
                        failed++;
                        break;
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                await Console.Error.WriteLineAsync($"Daemon '{unit}': could not update its unit ({ex.Message}).");
                failed++;
            }
        }

        return failed > 0 ? 1 : deferred > 0 ? 3 : 0;
    }

    /// <summary>
    /// The directory an update replaces in place, this install's <c>current</c>: a wrapper naming a daemon a
    /// previous layout kept there is this install's to repair, and one naming another install's is not.
    /// </summary>
    internal static string InstallDirectory(string daemonBinary) {
        var dir = Path.GetDirectoryName(Path.GetFullPath(daemonBinary));
        if (dir is null) return daemonBinary;

        var parent = Path.GetDirectoryName(dir);
        return parent is not null
            && string.Equals(Path.GetFileName(dir), "bin", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(parent), "current", StringComparison.OrdinalIgnoreCase)
                ? parent
                : dir;
    }

    /// <summary>The unattended post-update pass: every installed unit, never a reload of a daemon that did not accept the stop.</summary>
    async Task<int> RefreshAllAsync(LaunchdServiceManager launchd, Func<string, string> stabilize) {
        var failed  = 0;
        var started = time.GetTimestamp();
        TimeSpan TimeLeft() => RefreshDeadline - time.GetElapsedTime(started);

        foreach (var serviceId in launchd.ListInstalled()) {
            if (TimeLeft() < LaunchdServiceManager.RefreshCtlTimeout) {
                await Console.Out.WriteLineAsync("Out of time; the remaining daemons are checked on the next update.");
                break;
            }

            using var txn = await ServiceTxnLock.TryAcquireAsync(store, serviceId, TimeSpan.Zero, time);
            if (txn is null) {
                await Console.Out.WriteLineAsync($"Daemon '{serviceId}': another service operation is in progress, so its service unit change waits for the next update.");
                continue;
            }

            ReloadStop? stop = null;
            var outcome = launchd.RefreshUnit(
                serviceId, () => Proceeds((stop = StopForReload(serviceId, "now", whenIdle: true)).Value), TimeLeft, out var error, stabilize);

            switch (outcome) {
                case UnitRefresh.Reloaded:
                    await Console.Out.WriteLineAsync($"Daemon '{serviceId}': reloaded with its updated service unit.{OverrunNote(stop)}");
                    break;
                case UnitRefresh.Deferred:
                    await Console.Out.WriteLineAsync(
                        $"Daemon '{serviceId}': {DeferralReason(stop)}, so its service unit change waits for the next update. {ForceHint(serviceId)}");
                    break;
                case UnitRefresh.Unverified:
                    await Console.Out.WriteLineAsync(
                        $"Daemon '{serviceId}': launchd's state could not be read, so the check waits for the next update.");
                    break;
                case UnitRefresh.Failed:
                    await Console.Error.WriteLineAsync($"Daemon '{serviceId}': {error}");
                    failed++;
                    break;
            }
        }

        return failed == 0 ? 0 : 1;
    }

    /// <summary>One daemon, a reload, and one <c>refresh_outcome=</c> line for machine callers.</summary>
    async Task<int> RefreshForcedAsync(LaunchdServiceManager launchd, Func<string, string> stabilize) {
        UnitRefresh outcome;
        string?     error = null;
        ReloadStop? stop  = null;
        try {
            using var txn = await ServiceTxnLock.TryAcquireAsync(store, id, Wait(ForcedLockWait), time);
            if (txn is null) {
                outcome = UnitRefresh.Contended;
            } else {
                var started = time.GetTimestamp(); // the lock wait is not charged to the reload budget
                outcome = launchd.RefreshUnit(
                    id, () => Proceeds((stop = StopForReload(id, "force", whenIdle: false)).Value), () => RefreshDeadline - time.GetElapsedTime(started),
                    out error, stabilize, requirePositiveSpawnType: true);
            }
        } catch (Exception ex) {
            outcome = UnitRefresh.Failed;
            error   = ex.Message;
        }

        await Console.Error.WriteLineAsync($"refresh_outcome={RefreshToken(outcome)}");
        if (error is not null) await Console.Error.WriteLineAsync($"Daemon '{id}': {error}");
        await Console.Out.WriteLineAsync(outcome switch {
            UnitRefresh.Reloaded        => $"Daemon '{id}': reloaded at standard priority.{OverrunNote(stop)}",
            UnitRefresh.Current         => $"Daemon '{id}': already runs at standard priority.",
            UnitRefresh.NotLoaded       => $"Daemon '{id}': its service is not loaded; run `kcap daemon service start --name {id}`.",
            UnitRefresh.Deferred        => $"Daemon '{id}': the daemon {DeferralReason(stop)}.",
            UnitRefresh.Contended       => $"Daemon '{id}': another service operation is in progress. Try again shortly.",
            UnitRefresh.Unverified      => $"Daemon '{id}': launchd's state could not be verified.",
            UnitRefresh.UnitMissing     => $"Daemon '{id}': no service unit is installed.",
            UnitRefresh.UnitUnreadable  => $"Daemon '{id}': the service unit cannot be read.",
            UnitRefresh.UnitUnsupported => $"Daemon '{id}': the service unit cannot be brought to Standard; reinstall it with `kcap daemon service install --replace --verify --name {id}`.",
            _                           => $"Daemon '{id}': the reload failed.",
        });
        return ForcedExitCode(outcome);
    }

    static bool Proceeds(ReloadStop stop) => stop is ReloadStop.Exited or ReloadStop.Overran or ReloadStop.Restarting;

    static string OverrunNote(ReloadStop? stop) =>
        stop == ReloadStop.Overran ? " It was still stopping at the end of the wait and was ended by the reload; the reloaded daemon resumes its agents." : "";

    static string DeferralReason(ReloadStop? stop) => stop switch {
        ReloadStop.NoAnswer       => "did not answer the stop request",
        ReloadStop.RestartRefused => "is busy",
        _                         => "did not stop for the reload",
    };

    /// <summary>
    /// Asks the daemon to exit with its agents kept for the reloaded daemon to resume. Once it has accepted,
    /// the reload goes ahead even when it is still exiting at the end of the wait: it marked its agents for
    /// resume when it began stopping, and the bootout ends what is left. A daemon that predates the shutdown
    /// frame closes the connection unanswered; it is asked for a restart in <paramref name="legacyMode"/>
    /// instead, and keeps no resume ledger to lose. <paramref name="whenIdle"/> leaves a daemon running an
    /// eval or admitting a launch alone.
    /// </summary>
    ReloadStop StopForReload(string serviceId, string legacyMode, bool whenIdle) {
        if (ReloadStopper is { } stopper) return stopper(serviceId);

        var outcome = DaemonShutdownClient.StopAsync(
                store, serviceId, new ShutdownRequestDto("keep", "final", whenIdle), LaunchdServiceManager.ReloadExitWait, time,
                CancellationToken.None)
            .GetAwaiter().GetResult();

        return outcome switch {
            ShutdownOutcome.Exited  => ReloadStop.Exited,
            ShutdownOutcome.Overran => ReloadStop.Overran,
            ShutdownOutcome.Busy    => ReloadStop.RestartRefused,
            ShutdownOutcome.Refused => RequestLegacyRestart(serviceId, legacyMode) ? ReloadStop.Restarting : ReloadStop.RestartRefused,
            _                       => ReloadStop.NoAnswer,
        };
    }

    /// <summary><c>now</c> is applied only while idle, <c>force</c> ends whatever the daemon hosts. A
    /// <c>queued</c> answer is not an acceptance.</summary>
    bool RequestLegacyRestart(string serviceId, string mode) {
        try {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
            var reply = DaemonRestartClient.RequestAsync(store, serviceId, mode, cts.Token).GetAwaiter().GetResult();
            return reply is { Type: FrameType.RestartAck, Text: "restarting" };
        } catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) {
            return false;
        }
    }

    internal async Task<int> Install(string[] args, bool startNow) {
        var verify  = args.Contains("--verify");
        var replace = args.Contains("--replace");

        // --no-start withholds the start; --verify's whole job is to prove the started daemon is
        // ready. The two contradict — reject rather than silently start anyway (or silently skip
        // verification).
        if (verify && !startNow) {
            await Console.Error.WriteLineAsync("--no-start is incompatible with --verify.");
            return 1;
        }

        // --replace only has meaning inside the verify transaction engine (it selects the
        // ownership matrix in ServiceVerify.InstallVerifiedAsync) — a plain (non-verified) install
        // has no transaction to hand it to.
        if (replace && !verify) {
            await Console.Error.WriteLineAsync("install --replace requires --verify.");
            return 1;
        }

        var (retireId, retireError) = ParseRetire(args);
        if (retireError is not null) {
            await Console.Error.WriteLineAsync(retireError);
            return 1;
        }

        if (retireId is not null && !(replace && verify)) {
            await Console.Error.WriteLineAsync("install --retire requires --replace --verify.");
            return 1;
        }

        if (retireId is not null && retireId == id) {
            await Console.Error.WriteLineAsync("--retire names the service being installed; nothing to retire.");
            return 1;
        }

        string? retireProfile;
        try {
            retireProfile = DaemonCommands.ExtractFlagValue(args, "--retire-profile");
        } catch (ArgumentException ex) {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }
        if (retireProfile is not null && retireId is null) {
            await Console.Error.WriteLineAsync("--retire-profile requires --retire.");
            return 1;
        }

        var activate = args.Contains("--activate");
        if (ActivationRefusal(args) is { } activationRefusal) {
            foreach (var line in activationRefusal) await Console.Error.WriteLineAsync(line);
            return 1;
        }
        var expectedServer = Environment.GetEnvironmentVariable(ExpectedServer.Var);
        if (activate && MigrateLegacy is null) {
            await Console.Error.WriteLineAsync("install --activate cannot move saved sign-ins from here.");
            return 1;
        }

        if (await RefuseHostedCallerAsync(HostsCaller ?? HostsCallerOf(store), id, retireId, EnrolledServiceId(), args)) return 1;

        var daemonPath = UnitIdentity.ResolveDaemonBinary();
        if (daemonPath is null) { await Console.Error.WriteLineAsync(DaemonCommands.DaemonNotFoundMessage()); return 1; }

        var profileName = DaemonCommands.ExtractFlagValue(args, "--profile") ?? profiles.Resolution.ProfileName;
        if (activate && string.IsNullOrEmpty(profileName)) {
            await Console.Error.WriteLineAsync("install --activate needs a profile to activate; pass --profile.");
            return 1;
        }
        var env = CaptureUnitEnvironment(id, profileName);
        var activation = activate ? new ProfileActivation(root, profileName!, expectedServer!, id, env, MigrateLegacy!) : null;

        List<string> extra;
        try {
            extra = UnitCapacity(args, profileName);
        } catch (ArgumentException ex) {
            await Console.Error.WriteLineAsync(ex.Message);

            return 1;
        }

        var logPath = root.Path($"daemon-{id}.log");
        var spec    = new ServiceSpec(id, daemonPath, logPath, env, extra);

        if (verify) {
            // The CLI is the safety boundary for the viability precondition: prove the pinned profile resolves
            // to a valid server URL here too, so the transaction never destroys a working unit only to
            // install one whose daemon would exit config-invalid and never satisfy readiness.
            var profileUrlValid = await ServiceInstallViability.PinnedProfileServerUrlValidAsync(env, root);
            var exit = manager is LaunchdServiceManager launchd
                ? await new ServiceVerify(store, root, launchd,
                        n => DaemonPidProbe.ValidatedPid(store, n), (n, t) => HelloProbe.RunAsync(store, n, time, t),
                        time, profileViable: () => profileUrlValid, gateEnv: Environment.GetEnvironmentVariable)
                    .InstallVerifiedAsync(spec, replace: replace, CapacitorVersion.Current(), retireServiceId: retireId,
                        activation: activation, retireProfile: retireProfile)
                : await NewPollingVerify(() => profileUrlValid)
                    .InstallVerifiedAsync(spec, replace: replace, CapacitorVersion.Current(), retireServiceId: retireId,
                        activation: activation, retireProfile: retireProfile);
            if (exit != VerifyExit.Ok) return exit;
        } else {
            // Plain (non-verify) install serializes on the same per-label lock every other mutating
            // verb takes — a terminal install must not race an app-driven --replace --verify.
            var exit = await InstallPlain(spec, startNow);
            if (exit != 0) return exit;
        }

        // Closed-stdio tolerance for the entire success tail (not just the first line): the npm
        // grandchild shares the GUI's pipes, and by this point the real mutation already happened
        // — a broken pipe on any of these purely informational lines must never turn an
        // already-successful install into a crash/non-zero exit.
        try {
            if (verify) {
                await Console.Out.WriteLineAsync($"Service '{id}' installed (verified, {manager.Describe()}).");
                await Console.Out.WriteLineAsync($"  Daemon:    {CapacitorVersion.CurrentDisplay()} is running; the unit starts {daemonPath}");
            } else {
                await Console.Out.WriteLineAsync($"Service '{id}' installed ({manager.Describe()}).");
                await Console.Out.WriteLineAsync($"  {Supervision(manager)}");
            }

            // A reviewer switch frozen into a unit is worth saying out loud: the unit outlives the shell it
            // was captured from, so an operator who later changes the variable has no effect until they
            // reinstall. The line must state what the captured VALUE does, not assume it enables — since
            // these became opt-outs, a captured `0` DISABLES, and the old "the reviewer it enables stays on"
            // text was exactly backwards for that case. Classified through the same Core parser the daemon
            // reads, so the notice and the daemon can never disagree about a value's meaning.
            // The hosted-agy trio's state, said out loud for the same reason the consent flags are:
            // the unit outlives the shell, and a partial trio is never a working agy configuration —
            // silence here is how a reinstall that changed nothing goes unnoticed.
            var (agyPresent, agyMissing) = Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.Status(
                env, Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.SignInReachable);
            if (agyPresent && agyMissing.Count == 0
                && Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.MismatchedQuotaProject(env) is { } quotaProject) {
                var project = env[Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.ProjectKey];
                var remedy = Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.QuotaProjectRemedy(
                    env[Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.CredentialsKey],
                    Capacitor.Cli.Harness.Antigravity.AntigravityAdcTrio.ExistingCredentialsPath(GcloudConfig.ConfigDir(home)),
                    project);
                await Console.Out.WriteLineAsync(
                    $"  Antigravity: ADC trio captured, but its credentials bill quota project '{quotaProject}', not '{project}'. "
                  + $"Hosted agy fails every prompt if that project has no billing; to bill the unit's project, {remedy} "
                  + "(no reinstall needed).");
            } else if (agyPresent && agyMissing.Count == 0) {
                await Console.Out.WriteLineAsync(
                    "  Antigravity: ADC trio captured into the unit — hosted agy can authenticate.");
            } else if (agyPresent) {
                await Console.Out.WriteLineAsync(
                    $"  Antigravity: PARTIAL ADC capture — missing {string.Join(", ", agyMissing)}. "
                  + "Hosted agy cannot authenticate until the unit carries all three "
                  + "(run `gcloud auth application-default login`, then reinstall).");
            }

            foreach (var flag in ServiceEnvironment.CarriedConsentFlags(env)) {
                var effect = ReviewerConsent.IsEnabled(env[flag])
                    ? "keeps that reviewer ENABLED (already the default)"
                    : "DISABLES that reviewer";
                await Console.Out.WriteLineAsync(
                    $"  Reviewer:  {flag}={env[flag]} captured into the unit — {effect} for this service "
                  + "until you reinstall with a different value.");
            }

            await Console.Out.WriteLineAsync($"  Log:       {logPath}");
            await Console.Out.WriteLineAsync($"  Stop:      kcap daemon service stop --name {id}");
            await Console.Out.WriteLineAsync($"  Remove:    kcap daemon service uninstall{SystemFlag} --name {id}");
        } catch (IOException) { }

        return 0;
    }

    /// <summary>Runs the activation's viability and preparation, both of which touch no unit, ahead of a step that
    /// changes the machine; null when the activation may go on. The install repeats both under its own lock.</summary>
    static async Task<int?> ActivationPreparedAsync(
            ConfigRoot root, ProfileContext profiles, TokenStore? tokens, string serviceId, string[] args) {
        var profile = DaemonCommands.ExtractFlagValue(args, "--profile") ?? profiles.Resolution.ProfileName;
        if (string.IsNullOrEmpty(profile) || tokens is null) {
            await Console.Error.WriteLineAsync("install --activate needs a profile to activate; pass --profile.");
            return 1;
        }
        var unitEnv = new Dictionary<string, string>();
        if (Environment.GetEnvironmentVariable(ProfileOverrides.UrlVar) is { Length: > 0 } url) unitEnv[ProfileOverrides.UrlVar] = url;
        var activation = new ProfileActivation(root, profile, Environment.GetEnvironmentVariable(ExpectedServer.Var)!, serviceId,
            unitEnv, owner => tokens.MigrateLegacyAsync(owner));
        if (activation.Viability() is { } unviable) return ProfileActivation.Refusal(unviable);
        return await activation.PrepareAsync() is { } unprepared ? ProfileActivation.Refusal(unprepared) : null;
    }

    /// <summary>Why <c>--retire-profile</c> or <c>--activate</c> cannot run with these arguments, as the lines to print,
    /// or null.</summary>
    internal static string[]? ActivationRefusal(string[] args) {
        try {
            if (DaemonCommands.ExtractFlagValue(args, "--retire-profile") is not null && ParseRetire(args).Id is null)
                return ["--retire-profile requires --retire."];
        } catch (ArgumentException ex) {
            return [ex.Message];
        }
        if (!args.Contains("--activate")) return null;
        if (!(args.Contains("--replace") && args.Contains("--verify"))) return ["install --activate requires --replace --verify."];
        return string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ExpectedServer.Var))
            ? [$"install --activate requires {ExpectedServer.Var}.", "expect_server_required"]
            : null;
    }

    /// <summary>What the unit does for the daemon. kcap-service starts a user's daemon only once they sign in, as the
    /// Scheduled Task does.</summary>
    internal static string Supervision(IServiceManager manager) => manager switch {
        WindowsServiceManager              => "kcap-service runs from boot, starts your daemon when you sign in, and restarts it if it stops.",
        WindowsScheduledTaskServiceManager => "The Scheduled Task restarts it if it fails, and starts it when you sign in.",
        _                                  => "Auto-restarts on crash/SIGKILL; starts at login.",
    };

    /// <summary>The flag that names kcap-service on the verbs that install or remove it.</summary>
    string SystemFlag => manager is WindowsServiceManager ? " --system" : "";

    /// <summary>Plain install under the per-label service lock, matching stop/start/uninstall:
    /// null lock → the same coded-contention message, exit 1, without calling <c>Install</c>. Internal so
    /// the lock-contention path is testable without <see cref="UnitIdentity.ResolveDaemonBinary"/> in the loop.</summary>
    internal async Task<int> InstallPlain(ServiceSpec spec, bool startNow) {
        using var txn = await ServiceTxnLock.TryAcquireAsync(store, spec.ServiceId, Wait(TimeSpan.FromSeconds(10)), time);

        if (txn is null) return await RefuseContendedAsync(spec.ServiceId);

        var before = TryQuery(spec.ServiceId);
        if (manager.Install(spec, startNow, out var error)) return 0;

        await Console.Error.WriteLineAsync(InstallFailure(spec, manager.Describe(), error, before, TryQuery(spec.ServiceId)));
        return 1;
    }

    ServiceQuery? TryQuery(string serviceId) {
        try {
            return manager.Query(serviceId);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return null;
        }
    }

    /// <summary>Why a plain install failed. When the unit was already loaded: whether it still is, which
    /// daemon its unit names, and the command that reinstalls it. <paramref name="after"/> is read after
    /// the failure, because the install may already have stopped the old job.</summary>
    internal static string InstallFailure(
            ServiceSpec spec, string describe, string? error, ServiceQuery? before, ServiceQuery? after) {
        var id      = spec.ServiceId;
        var message = $"Could not install service '{id}' ({describe}): {error}";
        if (before is not { Probe: LabelProbe.Loaded }) return message;

        var reinstall = $"`kcap daemon service install --replace --verify --name {id}`";

        var unit = after?.UnitPresent == true ? after : before;
        var ours = UnitIdentity.SameDaemon(unit.BinaryPath, spec.DaemonBinaryPath);
        var runs = ours
            ? $"this install's daemon ({spec.DaemonBinaryPath})"
            : $"{unit.BinaryPath ?? "a daemon binary kcap could not read"}, not this install's daemon ({spec.DaemonBinaryPath})";

        var detail = after?.Probe switch {
            LabelProbe.Loaded => $"The service is still loaded, and its unit names {runs}.",
            LabelProbe.Absent => $"The service was loaded and is now stopped; its unit names {runs}.",
            _ => $"The service was loaded; kcap could not tell whether it still is (see `kcap daemon service status --name {id}`). Its unit names {runs}.",
        };
        var fix = ours && after?.Probe == LabelProbe.Loaded
            ? $"To reinstall it in place, run {reinstall}."
            : ours ? $"To install it again, run {reinstall}." : $"To point it at this install, run {reinstall}.";

        return $"{message}{Environment.NewLine}  {detail} {fix}";
    }

    internal async Task<int> Uninstall() {
        using var txn = await ServiceTxnLock.TryAcquireAsync(store, id, Wait(TimeSpan.FromSeconds(10)), time);

        if (txn is null) return await RefuseContendedAsync(id);

        var ended = await ServiceRemoval.EndAgentsAsync(store, id, time);

        if (!manager.Uninstall(id, out var error)) {
            await Console.Error.WriteLineAsync($"Could not uninstall service '{id}': {error}");
            return 1;
        }

        if (!ended) DaemonCommands.MarkLedgerInterrupted(store, id, time, Console.Error);

        await Console.Out.WriteLineAsync($"Service '{id}' uninstalled ({manager.Describe()}).");
        return 0;
    }

    /// <summary>
    /// Removes every installed unit whose daemon binary lies under <paramref name="dir"/>, and no
    /// other: a desktop app's uninstaller owns only the services that run its own copy, never one an
    /// npm or standalone install wrote.
    /// </summary>
    internal async Task<int> UninstallUnder(string dir) {
        if (manager.TryListInstalled() is not { } units) {
            await Console.Error.WriteLineAsync($"Could not list the installed services ({manager.Describe()}); nothing was uninstalled.");
            return 1;
        }

        var failed = false;

        foreach (var unit in units) {
            try {
                if (!Owned(unit)) continue;

                using var txn = await ServiceTxnLock.TryAcquireAsync(store, unit, Wait(TimeSpan.FromSeconds(5)), time);
                if (txn is null) {
                    await RefuseContendedAsync(unit);
                    failed = true;
                } else if (!Owned(unit)) {
                    // An install holding the lock may have repointed the unit at another copy of kcap.
                    continue;
                } else if (manager.Query(unit).Probe == LabelProbe.Unknown) {
                    // Ending the daemon first would leave it stopped beside a unit the supervisor cannot remove.
                    await Console.Error.WriteLineAsync($"Could not uninstall service '{unit}': {manager.Describe()} did not report its state; its daemon was left running.");
                    failed = true;
                } else {
                    var ended = await ServiceRemoval.EndAgentsAsync(store, unit, time);

                    if (!manager.Uninstall(unit, out var error)) {
                        await Console.Error.WriteLineAsync($"Could not uninstall service '{unit}': {error}");
                        failed = true;
                    } else {
                        if (!ended) DaemonCommands.MarkLedgerInterrupted(store, unit, time, Console.Error);
                        await Console.Out.WriteLineAsync($"Service '{unit}' uninstalled ({manager.Describe()}).");
                    }
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                await Console.Error.WriteLineAsync($"Could not uninstall service '{unit}': {ex.Message}");
                failed = true;
            }
        }

        return failed ? 1 : 0;

        bool Owned(string unit) =>
            manager.Status(unit).BinaryPath is { } binary && IsUnder(binary, dir, OperatingSystem.IsWindows());
    }

    /// <summary>
    /// Points every Scheduled Task or launchd job whose daemon binary lies under <paramref name="dir"/> at this
    /// install's daemon, keeping the rest of its unit, so another install's folder can be deleted without stranding
    /// the daemon. A running daemon is stopped with its agents kept for the repointed one to resume; a busy one stays
    /// on the old binary and fails the run, so the caller keeps that folder.
    /// </summary>
    /// <param name="daemonPath">Test seam; production resolves this install's daemon.</param>
    internal async Task<int> RepointFrom(string dir, string? daemonPath = null) {
        daemonPath ??= UnitIdentity.ResolveDaemonBinary();
        if (daemonPath is null) {
            await Console.Error.WriteLineAsync(DaemonCommands.DaemonNotFoundMessage());
            return 1;
        }

        var launchd = manager as LaunchdServiceManager;
        if (launchd is not null ? CanonicalPath.IsWithin(daemonPath, dir) : IsUnder(daemonPath, dir, OperatingSystem.IsWindows())) {
            await Console.Error.WriteLineAsync($"This install's daemon ({daemonPath}) is inside {dir}; nothing was repointed.");
            return 1;
        }

        if (manager.TryListInstalled() is not { } units) {
            await Console.Error.WriteLineAsync($"Could not list the installed services ({manager.Describe()}); nothing was repointed.");
            return 1;
        }

        if (launchd is not null) return await RepointLaunchdAsync(launchd, units, dir, daemonPath);

        var failed = false;

        foreach (var unit in units) {
            try {
                if (!Owned(unit)) continue;

                if (manager is not WindowsScheduledTaskServiceManager tasks) {
                    await Console.Error.WriteLineAsync(
                        $"Daemon '{unit}': {manager.Describe()} runs it from {dir}, and only a launchd job or a Scheduled Task can be repointed. Run `kcap daemon service install --replace --verify{SystemFlag} --name {unit}` from this install.");
                    failed = true;
                    continue;
                }

                if ((HostsCaller ?? HostsCallerOf(store))(unit)) {
                    await Console.Error.WriteLineAsync(HostedCaller.Refusal(unit, $"`kcap daemon service repoint --from {dir}`"));
                    failed = true;
                    continue;
                }

                using var txn = await ServiceTxnLock.TryAcquireAsync(store, unit, Wait(TimeSpan.FromSeconds(5)), time);
                if (txn is null) {
                    await RefuseContendedAsync(unit);
                    failed = true;
                    continue;
                }

                // An install holding the lock may have repointed the unit already.
                if (!Owned(unit)) continue;

                var outcome = tasks.RepointDaemon(unit, daemonPath, () => Proceeds(StopForReload(unit, "now", whenIdle: true)), out var error);
                switch (outcome) {
                    case UnitRefresh.Reloaded:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': now runs {daemonPath}; it restarted and resumes its agents.");
                        break;
                    case UnitRefresh.NotLoaded or UnitRefresh.Current:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': runs {daemonPath} from its next start.");
                        break;
                    case UnitRefresh.Deferred:
                        await Console.Error.WriteLineAsync($"Daemon '{unit}' is busy, so it still runs from {dir}. Try again once it is idle.");
                        failed = true;
                        break;
                    default:
                        await Console.Error.WriteLineAsync($"Daemon '{unit}': could not repoint it ({error ?? RefreshToken(outcome)}).");
                        failed = true;
                        break;
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                await Console.Error.WriteLineAsync($"Could not repoint service '{unit}': {ex.Message}");
                failed = true;
            }
        }

        return failed ? 1 : 0;

        bool Owned(string unit) =>
            manager.Status(unit).BinaryPath is { } binary && IsUnder(binary, dir, OperatingSystem.IsWindows());
    }

    /// <summary>A stopped job is left stopped. A daemon that does not stop for the reload makes the run exit 3 rather
    /// than 1, which tells the caller a later attempt may succeed.</summary>
    async Task<int> RepointLaunchdAsync(LaunchdServiceManager launchd, IReadOnlyList<string> units, string dir, string daemonPath) {
        var (failed, deferred) = (false, false);

        foreach (var unit in units.Union(store.RepointPreimageNames())) {
            var preimage = store.RepointPreimagePath(unit);
            bool Within(string? binary) => binary is not null && CanonicalPath.IsWithin(binary, dir);

            // Whether the unit runs from dir; null once it has said why kcap cannot tell. A preimage marks a run cut short
            // with the plist already rewritten, and launchd runs the program it loaded whatever the plist now says. The
            // caller may delete dir on success, so nothing kcap cannot read passes as unrelated.
            async Task<bool?> OwnedAsync() {
                if (File.Exists(preimage)) return true;

                var unknown = launchd.UnitUnreadable(unit) ? "its unit could not be read"
                    : File.Exists(launchd.UnitPath(unit)) && !launchd.DeclaresOwnLabel(unit) ? $"its plist does not declare the label {LaunchdUnit.Label(unit)}"
                    : null;
                if (unknown is null) {
                    if (Within(launchd.UnitBinary(unit))) return true;

                    var job = launchd.LoadedJob(unit);
                    if (Within(job.Program)) return true;
                    if (job is { Label: LabelProbe.Absent } or { Program: not null }) return false;

                    unknown = job.Label == LabelProbe.Unknown ? "launchd's state for its job could not be read" : "launchd does not show the program its job runs";
                }

                await Console.Error.WriteLineAsync($"Daemon '{unit}': {unknown}, so kcap cannot tell whether it runs from {dir}.");
                return null;
            }

            try {
                if (await OwnedAsync() is not { } owned) {
                    failed = true;
                    continue;
                }
                if (!owned) continue;

                if ((HostsCaller ?? HostsCallerOf(store))(unit)) {
                    await Console.Error.WriteLineAsync(HostedCaller.Refusal(unit, $"`kcap daemon service repoint --from {dir}`"));
                    failed = true;
                    continue;
                }

                using var txn = await ServiceTxnLock.TryAcquireAsync(store, unit, Wait(TimeSpan.FromSeconds(5)), time);
                if (txn is null) {
                    await RefuseContendedAsync(unit);
                    failed = true;
                    continue;
                }

                // An install holding the lock may have repointed the unit already, or changed it since the first read.
                if (await OwnedAsync() is not { } stillOwned) {
                    failed = true;
                    continue;
                }
                if (!stillOwned) continue;

                ReloadStop? stop    = null;
                var         started = time.GetTimestamp();
                var outcome = launchd.RefreshUnit(
                    unit, () => Proceeds((stop = StopForReload(unit, "now", whenIdle: true)).Value), () => RefreshDeadline - time.GetElapsedTime(started),
                    out var error, binary => Within(binary) ? daemonPath : binary, leaveStoppedUnloaded: true, preimagePath: preimage);

                var runs = launchd.UnitBinary(unit);
                if (outcome is (UnitRefresh.Reloaded or UnitRefresh.NotLoaded or UnitRefresh.Current) && Within(runs)) {
                    await Console.Error.WriteLineAsync(
                        $"Daemon '{unit}': its unit still runs {runs}, which kcap cannot rewrite. Run `kcap daemon service install --replace --verify --name {unit}` from this install.");
                    failed = true;
                    continue;
                }

                switch (outcome) {
                    case UnitRefresh.Reloaded:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': now runs {runs}; it restarted and resumes its agents.{OverrunNote(stop)}");
                        break;
                    case UnitRefresh.NotLoaded or UnitRefresh.Current:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': runs {runs} from its next start.");
                        break;
                    case UnitRefresh.UnitMissing:
                        await Console.Out.WriteLineAsync($"Daemon '{unit}': no service unit is installed, so nothing was repointed.");
                        break;
                    case UnitRefresh.Deferred:
                        await Console.Error.WriteLineAsync($"Daemon '{unit}' {DeferralReason(stop)}, so it still runs from {dir}. Try again once it is idle.");
                        deferred = true;
                        break;
                    default:
                        await Console.Error.WriteLineAsync($"Daemon '{unit}': could not repoint it ({error ?? RefreshToken(outcome)}).");
                        failed = true;
                        break;
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
                await Console.Error.WriteLineAsync($"Could not repoint service '{unit}': {ex.Message}");
                failed = true;
            }
        }

        return failed ? 1 : deferred ? 3 : 0;
    }

    internal static string? UnderArg(string[] rest) => DirectoryArg(rest, "--under");

    /// <summary>The folder <paramref name="flag"/> names: null without the flag, empty when its value is missing,
    /// blank or another flag.</summary>
    internal static string? DirectoryArg(string[] rest, string flag) {
        var at = Array.IndexOf(rest, flag);
        if (at < 0) return null;
        var value = at + 1 < rest.Length ? rest[at + 1] : "";
        return string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal) ? "" : value;
    }

    internal static bool IsUnder(string path, string dir, bool ignoreCase) {
        // A filesystem root keeps its separator through the trim.
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        var root = Path.EndsInDirectorySeparator(trimmed) ? trimmed : trimmed + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>Routes plain vs <c>--verify</c> starts: launchd through its transaction engine, every
    /// other manager through <see cref="PollingServiceVerify"/>.</summary>
    internal async Task<int> Start(string[] args) {
        if (!args.Contains("--verify")) return await StartPlain(waitOutOthers: true);
        if (manager is LaunchdServiceManager) return await StartVerified();

        var exit = await NewPollingVerify().StartVerifiedAsync(id);
        if (exit == VerifyExit.Ok) {
            try { await Console.Out.WriteLineAsync($"Service '{id}' started (verified)."); } catch (IOException) { }
        }
        return exit;
    }

    PollingServiceVerify NewPollingVerify(Func<bool>? profileViable = null) =>
        new(store, manager, n => DaemonPidProbe.ValidatedPid(store, n), (n, t) => HelloProbe.RunAsync(store, n, time, t), time,
            profileViable, endsManualOwner: OperatingSystem.IsWindows(),
            bootBudget: OperatingSystem.IsWindows() ? PollingServiceVerify.DefaultBootBudget : null,
            endNotePath: manager is WindowsScheduledTaskServiceManager
                ? n => WindowsTaskUnit.StderrPath(root.Path($"daemon-{n}.log"))
                : null);

    /// <param name="waitOutOthers">The verb a person typed, which waits out another operation rather than
    /// failing on it; the ensure ladder keeps the short wait its callers budget for.</param>
    async Task<int> StartPlain(bool waitOutOthers = false) {
        using var txn = waitOutOthers
            ? await AcquireWaitingOutOthersAsync()
            : await ServiceTxnLock.TryAcquireAsync(store, id, Wait(TimeSpan.FromSeconds(10)), time);

        if (txn is null) return await RefuseContendedAsync(id);

        if (!manager.Start(id, out var error)) {
            await Console.Error.WriteLineAsync($"Could not start service '{id}': {error}");
            return 1;
        }

        await Console.Out.WriteLineAsync($"Service '{id}' started.");
        return 0;
    }

    /// <summary>
    /// Shortens the readiness window of <c>kcap daemon service start --verify</c>, in whole milliseconds, so the
    /// real-process tests of its lock and stdio handling need not sit out the default. Honoured in production: a
    /// shorter window can end a start that would still have become ready.
    /// </summary>
    internal const string StartVerifyForwardBudgetEnvVar = "KCAP_SERVICE_START_VERIFY_FORWARD_BUDGET_MS";

    /// <summary>The override's value when it is a positive whole number of milliseconds below the default, else null
    /// for the default: it can shorten the window but never lengthen it.</summary>
    internal static TimeSpan? ShortenedStartForwardBudget(string? milliseconds) =>
        int.TryParse(milliseconds, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
     && ms > 0
     && TimeSpan.FromMilliseconds(ms) < ServiceVerify.DefaultForwardBudget
            ? TimeSpan.FromMilliseconds(ms)
            : null;

    /// <summary>
    /// <c>--verify</c>: hands off to the <see cref="ServiceVerify"/> transaction engine, which
    /// acquires the <see cref="ServiceTxnLock"/> itself — no double-acquire here.
    /// </summary>
    async Task<int> StartVerified() {
        var engine = new ServiceVerify(store, root, (LaunchdServiceManager)manager,
            n => DaemonPidProbe.ValidatedPid(store, n), (n, t) => HelloProbe.RunAsync(store, n, time, t), time,
            forwardBudget: ShortenedStartForwardBudget(Environment.GetEnvironmentVariable(StartVerifyForwardBudgetEnvVar)),
            gateEnv: Environment.GetEnvironmentVariable);
        var exit = await engine.StartVerifiedAsync(id);

        // Same closed-stdio tolerance as the engine's own Say: a broken pipe on this purely
        // informational line must not turn an already-successful verified start into a crash.
        if (exit == VerifyExit.Ok) {
            try { await Console.Out.WriteLineAsync($"Service '{id}' started (verified)."); }
            catch (IOException) { }
        }

        return exit;
    }

    internal async Task<int> Stop(string[] args) {
        using var txn = await AcquireWaitingOutOthersAsync();

        if (txn is null) return await RefuseContendedAsync(id);

        var request = new ShutdownRequestDto(args.Contains("--keep-agents") ? "keep" : "end", "final");
        var deadline = time.GetUtcNow() + DaemonCommands.StopExitWait;
        var outcome = DaemonPidProbe.ValidatedPid(store, id) is null
            ? ShutdownOutcome.Exited
            : await DaemonShutdownClient.StopAsync(store, id, request, DaemonCommands.StopExitWait, time, CancellationToken.None);
        var exited  = outcome == ShutdownOutcome.Exited || DaemonPidProbe.ValidatedPid(store, id) is null;

        if (request.Agents == "keep" && manager.StopEndsAgents && !(exited && await ReleasedByManagerAsync(deadline))) {
            await Console.Error.WriteLineAsync(
                $"The daemon '{id}' could not be confirmed stopped, and ending it through {manager.Describe()} would lose its agents. "
              + "Try again shortly, or run it without --keep-agents to stop the daemon and end them.");
            return 1;
        }

        if (!manager.Stop(id, out var error)) {
            await Console.Error.WriteLineAsync($"Could not stop service '{id}': {error}");
            return 1;
        }

        var interrupted = exited ? 0 : DaemonCommands.MarkLedgerInterrupted(store, id, time, Console.Error, DaemonCommands.KeepsSavedResumes(request, outcome));

        await Console.Out.WriteLineAsync($"Service '{id}' stopped (still installed).");
        if (request.Agents == "keep") {
            var (resuming, midTurn) = ResumingEntries();
            await Console.Out.WriteLineAsync(DescribeKeptAgents(resuming, midTurn, interrupted));
        }
        return 0;
    }

    /// <summary>A daemon removes its pid file before it saves its agents, so only the manager can say it has ended.</summary>
    async Task<bool> ReleasedByManagerAsync(DateTimeOffset deadline) {
        while (manager.HoldsProcess(id)) {
            if (time.GetUtcNow() >= deadline) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(200), time);
        }
        return true;
    }

    /// <summary>The entries saved for the next start, and how many of those agents were mid-turn when stopped.</summary>
    (int Resuming, int MidTurn) ResumingEntries() {
        try {
            var resuming = ResumeLedgerStore.For(store, id).ReadAll().Where(e => e.State == ResumeState.Resuming).ToList();
            return (resuming.Count, resuming.Count(e => e.AwaitingInput == false));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return (0, 0);
        }
    }

    /// <summary>What a keep-agents stop left for the next start. A kept agent's process does not survive the
    /// stop on any platform: the daemon ends it, and the next one launches it again on its saved session, so a
    /// turn in flight is cut off. Agents the stop had to end mid-run are not brought back at all.</summary>
    internal static string DescribeKeptAgents(int kept, int midTurn, int interrupted) {
        var line = kept == 0 ? "No agents were left for the next start to resume."
                 : kept == 1 ? "Stopped 1 agent; the next start relaunches it and resumes its session."
                 : $"Stopped {kept} agents; the next start relaunches them and resumes their sessions.";

        line += midTurn switch {
            <= 0             => "",
            1 when kept == 1 => " It was mid-turn: that turn was cut off, and the resumed session is told to check what finished.",
            1                => " 1 of them was mid-turn: that turn was cut off, and its resumed session is told to check what finished.",
            _                => $" {midTurn} of them were mid-turn: those turns were cut off, and each resumed session is told to check what finished.",
        };

        return interrupted == 0 ? line
             : $"{line} {Agents(interrupted)} ended mid-run; the next start does not resume {(interrupted == 1 ? "it" : "them")}.";

        static string Agents(int n) => n == 1 ? "1 agent" : $"{n} agents";
    }

    /// <summary>How long plain <c>start</c> and <c>stop</c> wait out another operation on the same service. The
    /// desktop app starts a daemon service it sees stopped and holds the lock through that daemon's boot, so a
    /// start typed straight after a stop can find the lock taken.</summary>
    internal static readonly TimeSpan WaitOutOthers = TimeSpan.FromSeconds(60);

    /// <summary>Long enough that an ordinary hand-over between two verbs passes without a word.</summary>
    static readonly TimeSpan QuietWait = TimeSpan.FromSeconds(2);

    Task<ServiceTxnLock?> AcquireWaitingOutOthersAsync() =>
        ServiceTxnLock.AcquireWaitingAsync(store, id, WaitOutOthers, QuietWait, time, async holder => {
            try {
                await Console.Error.WriteLineAsync(WaitingLine(id, holder, WaitOutOthers - QuietWait, time.GetUtcNow()));
            } catch (IOException) { }
        });

    /// <summary>Refuses with exit 1, naming who holds the lock when it recorded itself.</summary>
    async Task<int> RefuseContendedAsync(string serviceId, string? consequence = null) {
        var line = ContentionLine(serviceId, ServiceTxnHolder.Read(store, serviceId), time.GetUtcNow());
        await Console.Error.WriteLineAsync(consequence is null ? line : $"{line} {consequence}");
        return 1;
    }

    internal static string WaitingLine(string serviceId, ServiceTxnHolder? holder, TimeSpan remaining, DateTimeOffset now) {
        var held = holder is null ? "" : $": {holder.Describe(now)}";
        return $"Another service operation on '{serviceId}' is in progress{held}. Waiting up to {(int) remaining.TotalSeconds}s for it to finish.";
    }

    internal static string ContentionLine(string serviceId, ServiceTxnHolder? holder, DateTimeOffset now) => holder is null
        ? $"Another service operation is in progress for '{serviceId}'. Try again shortly."
        : $"Another service operation is in progress for '{serviceId}': {holder.Describe(now)}. Try again once it finishes.";

    internal async Task<int> Status() {
        await StaleTxnMarker.SettleAsync(store, manager, id, time);
        ServiceStatus status;
        try {
            status = manager.Status(id);
        } catch (InvalidOperationException ex) {
            await Console.Error.WriteLineAsync($"Could not read the state of service '{id}' ({manager.Describe()}): {ex.Message}");
            return 1;
        }
        await Console.Out.WriteLineAsync($"Service '{id}': {status.State} ({manager.Describe()})");
        if (status.BinaryPath is { } bin) await Console.Out.WriteLineAsync($"  binary: {bin}");
        if (manager is WindowsServiceManager windows && OperatingSystem.IsWindows()) {
            var (daemon, server) = windows.Supervision();
            var stopped = new LocalEdition.RegistryLocalServerEnrollmentStore().Read()?.Stopped;
            foreach (var line in ServiceSupervisionLines.For(id, status.State == ServiceState.NotInstalled ? null : daemon, server, stopped))
                await Console.Out.WriteLineAsync(line);
        }
        if (ServiceTxnMarker.Exists(store, id) && !ServiceTxnLock.IsHeld(store, id))
            await Console.Out.WriteLineAsync(UnfinishedTxnLines(
                id, ServiceTxnMarker.Read(store, id), ServiceTxnMarker.WrittenAt(store, id)));
        return 0;
    }

    /// <summary>The human status lines for a marker no running operation holds.</summary>
    internal static string UnfinishedTxnLines(string id, TxnMarker? marker, DateTimeOffset? writtenAt) {
        var what = marker is null ? "operation" : marker.Operation;
        var where = marker is null ? "" : $" at '{marker.Phase}'";
        var when = writtenAt is { } at ? $" ({at.ToLocalTime():yyyy-MM-dd HH:mm})" : "";
        return $"  An earlier service {what} did not finish: it stopped{where}{when}.\n"
             + $"  Repair it with: kcap daemon service install --replace --verify --name {id}";
    }

    internal async Task<int> StatusJson() {
        await StaleTxnMarker.SettleAsync(store, manager, id, time);
        var query           = manager.Query(id);
        var installBinary   = UnitIdentity.ResolveDaemonBinary();
        var daemonPid       = DaemonPidProbe.ValidatedPid(store, id);
        var txnActive       = ServiceTxnLock.IsHeld(store, id);
        var txnMarker       = ServiceTxnMarker.Exists(store, id);
        var marker          = txnMarker ? ServiceTxnMarker.Read(store, id) : null;
        var markedAt        = txnMarker ? ServiceTxnMarker.WrittenAt(store, id) : null;
        var (unitProfile, unitServerUrl, unitExpectedServer, unitConsentSeed) = UnitEnvEvidence(query.UnitPresent);

        var supervisor = ServiceManagerFactory.SupervisorWord(manager);
        bool? upgrade = null, installable = null, adopted = null, runsServer = null;
        if (OperatingSystem.IsWindows()) {
            upgrade     =manager is WindowsServiceManager ? WindowsServiceBinaries.UpgradeAvailable() : null;
            installable = manager is WindowsScheduledTaskServiceManager && WindowsServiceBinaries.Bundled() is not null;
            if (manager is WindowsServiceManager windows) {
                adopted    = query.UnitPresent ? windows.Supervision().Daemon?.Adopted : null;
                runsServer = new LocalEdition.RegistryLocalServerEnrollmentStore().Read() is not null;
            }
        }

        var (json, exitCode) = ServiceStatusRender.Render(
            query, id, installBinary, daemonPid, txnMarker, txnActive,
            unitProfile, unitServerUrl, unitExpectedServer, unitConsentSeed,
            marker, markedAt, supervisor, upgrade, installable, adopted, runsServer);

        if (json is null) {
            await Console.Error.WriteLineAsync($"Could not determine service status for '{id}' ({manager.Describe()}).");
            return exitCode;
        }

        await Console.Out.WriteLineAsync(json);
        return exitCode;
    }

    /// <summary>
    /// The flow's daemon-install ladder: from a fresh status read, install or start so the machine is
    /// reachable, baking the born-<c>prompt</c> consent-seed directive on install and gating the start
    /// exactly as an app-managed start is. A gate refusal exits with the verify transaction's coded
    /// exit plus one <c>start_gate_reason=</c> line, mapped machine-readably to
    /// <c>recovery_surface=takeover|reinstall|attention</c> (the pinned <see cref="ReasonRouting"/>
    /// table) — never guessed at from prose. On non-launchd the ladder degrades to plain install/start
    /// (no gates, no rollback); the JSON reports <c>verified:false</c> so the flow's copy can say so.
    /// On launchd a resolvable profile is required up front — a unit baked without one could never
    /// pass the start gate's identity half, so ensure refuses rather than report a dead-end install.
    /// </summary>
    internal async Task<int> Ensure(string[] args) {
        var json        = args.Contains("--json");
        // Same explicit-flag-wins-then-resolved default as Install: the gate's identity half needs a
        // non-empty KCAP_PROFILE, so a bare `ensure` on launchd must still carry the resolved name.
        var profileName = DaemonCommands.ExtractFlagValue(args, "--profile") ?? profiles.Resolution.ProfileName;

        var (result, exit) = await EvaluateEnsureAsync(profileName);

        return await Report(result, exit, json);
    }

    /// <summary>
    /// The ladder alone: what <see cref="Ensure"/> decided and did, with no console output of its own
    /// and no reporting.
    ///
    /// <para><b>The one place the operation is composed</b>, so the browser flow and the verb cannot end
    /// up running different ladders — the same split <c>DaemonShimCommands.EvaluateAsync</c> has, and for
    /// the same reason.</para>
    ///
    /// <para><b>Not silent, though.</b> The mutating arms run the verify engine, which writes its coded
    /// tokens to stderr; what this method drops is the verb's own reporting, not the transaction's
    /// diagnostics. A caller that owns the terminal has to stop competing for it first.</para>
    /// </summary>
    /// <param name="retireServiceId">Retired by the install arm's transaction; the start arms never retire.</param>
    internal async Task<(ServiceEnsureJson Result, int Exit)> EvaluateEnsureAsync(
            string? profileName, string? retireServiceId = null) {
        await StaleTxnMarker.SettleAsync(store, manager, id, time);
        var query     = manager.Query(id);
        var daemonPid = DaemonPidProbe.ValidatedPid(store, id);
        var txnActive = ServiceTxnLock.IsHeld(store, id);
        var txnMarker = ServiceTxnMarker.Exists(store, id);

        // The classifier gets the job pid plus whether THIS manager can supply one: on launchd,
        // already-enabled additionally requires the running job to own the validated daemon pid
        // (systemd/Windows cannot report one, so their coarser verified:false arm stands).
        var decision = EnsureClassifier.Classify(
            query.Probe, query.State, query.UnitPresent, daemonPid, txnMarker, txnActive,
            query.JobPid, manager is LaunchdServiceManager);

        var state = ServiceStateToken(query);

        // On launchd the start gate's identity half demands a non-empty invoking KCAP_PROFILE, so a
        // unit baked without one can never be gated-started — installing it bakes a dead end. Fail
        // closed with a coded reason rather than letting the install report success. (A URL-only
        // unit is only coherent off-macOS, where there is no gate; there the plain arms stand.)
        if (LaunchdProfileRefusal(manager is LaunchdServiceManager, profileName, decision.Action)) {
            var refusedAction = decision.Action == EnsureAction.Install ? "install" : "start";
            return (new ServiceEnsureJson(id, state, refusedAction, "refused", null, "no_profile_configured"), 1);
        }

        switch (decision.Action) {
            case EnsureAction.AlreadyEnabled:
                return (new ServiceEnsureJson(id, state, "none", "already_enabled"), 0);
            case EnsureAction.Attention:
                return (new ServiceEnsureJson(id, state, "none", "attention", null, decision.Reason), 1);
            case EnsureAction.Install:
                return await EnsureInstall(profileName, state, retireServiceId);
            case EnsureAction.Start:
                return await EnsureStart(profileName, state);
            default:
                // Unreachable: Classify is total over EnsureAction. Kept as a fail-closed tail so an
                // added enum member can never fall through to exit 0.
                return (new ServiceEnsureJson(id, state, "none", "attention", null, "status_unknown"), 1);
        }
    }

    /// <summary>
    /// The server URL the unit bakes as <c>KCAP_EXPECT_SERVER_URL</c>, or null when none resolves.
    /// An explicit <c>--profile P</c> resolves P's own URL (a flag naming a different profile than
    /// the active one must not bake the active profile's URL — the unit would refuse to boot);
    /// otherwise the resolved profile's.
    /// </summary>
    async Task<string?> ResolveServerUrlAsync(string? profileName) =>
        profileName is null
            ? profiles.Resolution.ServerUrl
            : await ResolveNamedProfileServerUrlAsync(profileName);

    async Task<string?> ResolveNamedProfileServerUrlAsync(string profileName) {
        var config = await AppConfig.LoadProfileConfig(root);
        return config.Profiles.TryGetValue(profileName, out var p) ? p.ServerUrl : null;
    }

    /// <summary>Wire token for the fresh-read state. An Unknown probe is reported as "unknown" rather
    /// than falling through to a state value — the same never-masquerade rule status --json applies.
    /// A unit that is present but stopped reads <c>NotInstalled</c> on launchd (the label is not
    /// loaded) yet is genuinely installed — derive from unit presence so the JSON never pairs
    /// <c>state:"not_installed"</c> with <c>action:"start"</c>.</summary>
    internal static string ServiceStateToken(ServiceQuery q) => q.Probe == LabelProbe.Unknown
        ? "unknown"
        : q.State switch {
            ServiceState.NotInstalled when q.UnitPresent => "installed",
            ServiceState.NotInstalled => "not_installed",
            ServiceState.Installed    => "installed",
            ServiceState.Running      => "running",
            _                         => "unknown",
        };

    /// <summary>Emit one ensure result: JSON on stdout when <c>--json</c>, a human line otherwise.
    /// The exit code is decided by the caller, never derived from the outcome string.
    ///
    /// <para>The two stderr lines are derived from the result rather than written where the row was
    /// decided, so the ladder itself reports nothing: <c>recovery_surface=</c> wherever a surface was
    /// mapped, and the install hint for the one refusal a user can act on directly.</para></summary>
    async Task<int> Report(ServiceEnsureJson result, int exit, bool json) {
        if (result.Reason == "daemon_not_found")
            await Console.Error.WriteLineAsync(DaemonCommands.DaemonNotFoundMessage());

        if (result.Recovery is { } surface)
            await Console.Error.WriteLineAsync($"recovery_surface={surface}");

        if (json) {
            await Console.Out.WriteLineAsync(ServiceEnsureRender.RenderJson(result));
            return exit;
        }

        var line = result.Outcome switch {
            "already_enabled" => $"Service '{id}' is already enabled.",
            "attention"       => $"Service '{id}': {result.Reason} — no changes made.",
            "installed"       => $"Service '{id}' installed ({(result.Verified ? "verified" : "plain")}).",
            "started"         => $"Service '{id}' started ({(result.Verified ? "verified" : "plain")}).",
            "refused"         => $"Service '{id}': {result.Reason}{(result.Recovery is { } r ? $" — {r} needed" : "")}.",
            _                 => $"Service '{id}': unexpected outcome '{result.Outcome}'.",
        };
        await Console.Out.WriteLineAsync(line);
        return exit;
    }

    /// <summary>Install arm of <see cref="Ensure"/>: force-bake the born-<c>prompt</c> directive (and the
    /// expected-server pin the identity half of the start gate re-reads), then run the verified
    /// transaction on launchd (or on Windows when retiring a renamed service) or a plain install
    /// elsewhere.</summary>
    async Task<(ServiceEnsureJson, int)> EnsureInstall(string? profileName, string state, string? retireServiceId) {
        if (HostedTarget(HostsCaller ?? HostsCallerOf(store), id, retireServiceId, EnrolledServiceId()) is { } host) {
            var profile = profileName is null ? "" : $" --profile {profileName}";
            await Console.Error.WriteLineAsync(HostedCaller.Refusal(host, $"`kcap daemon service ensure --name {id}{profile}`"));
            return (new ServiceEnsureJson(id, state, "install", "refused", null, "hosted_caller"), 1);
        }

        var serverUrl = await ResolveServerUrlAsync(profileName);
        if (serverUrl is null)
            return (new ServiceEnsureJson(id, state, "install", "refused", null, "no_server_configured"), 1);

        var daemonPath = UnitIdentity.ResolveDaemonBinary();
        if (daemonPath is null)
            return (new ServiceEnsureJson(id, state, "install", "refused", null, "daemon_not_found"), 1);

        // The app's MutationEnv overlay, in-process: seed born-prompt + the expected server the gate
        // and the daemon's own boot both re-read. Everything else comes from the ambient capture.
        var env = EnsureUnitEnv(profileName, serverUrl, ServiceEnvironment.Capture(profileName, root, home));
        env["KCAP_DAEMON_SUPERVISED"] = id;
        var logPath = root.Path($"daemon-{id}.log");
        var spec    = new ServiceSpec(id, daemonPath, logPath, env, []);

        StartGateReason? gateReason = null;
        string? viabilityReason = null;
        string? bootRefusalToken = null;
        var verified = manager is LaunchdServiceManager;
        int exit;
        if (manager is LaunchdServiceManager) {
            var profileUrlValid = await ServiceInstallViability.PinnedProfileServerUrlValidAsync(env, root);
            var engine = new ServiceVerify(store, root, (LaunchdServiceManager)manager,
                n => DaemonPidProbe.ValidatedPid(store, n), (n, t) => HelloProbe.RunAsync(store, n, time, t),
                time, profileViable: () => profileUrlValid, gateEnv: EnsureGateEnv(profileName, serverUrl));
            exit = await engine.InstallVerifiedAsync(spec, replace: false, CapacitorVersion.Current(), retireServiceId);
            // InstallVerifiedAsync never returns StartGate — its gated refusals are viability/drift —
            // so gateReason stays null here and StartGate recovery never fires from the install arm.
            gateReason       = engine.LastGateReason;
            viabilityReason  = engine.LastViabilityReason;
            bootRefusalToken = engine.LastBootRefusalToken;
        } else if (retireServiceId is not null) {
            // Only the verified install retires, so a rename takes it over the plain one.
            var profileUrlValid = await ServiceInstallViability.PinnedProfileServerUrlValidAsync(env, root);
            exit = await NewPollingVerify(() => profileUrlValid)
                .InstallVerifiedAsync(spec, replace: false, CapacitorVersion.Current(), retireServiceId);
            verified = true;
        } else {
            exit = await InstallPlain(spec, startNow: true);
        }

        if (exit != 0) return EnsureFailure(exit, gateReason, state, "install", viabilityReason, bootRefusalToken, verified);
        return (new ServiceEnsureJson(id, state, "install", "installed", Verified: verified), 0);
    }

    /// <summary>Pure: whether a launchd ensure run must refuse for want of a profile name. The start
    /// gate's identity half demands a non-empty invoking <c>KCAP_PROFILE</c>, so a unit baked without
    /// one can never be gated-started — installing it would bake a dead end. Only launchd gates at
    /// all, so URL-only installs stay coherent off-macOS (no gate); the predicate takes
    /// <c>isLaunchd</c> rather than the manager so it is testable without a real launchd manager.</summary>
    internal static bool LaunchdProfileRefusal(bool isLaunchd, string? profileName, EnsureAction action) =>
        isLaunchd && string.IsNullOrEmpty(profileName) && action is EnsureAction.Install or EnsureAction.Start;

    /// <summary>Pure: the unit env for an ensure install — the ambient capture, overlaid with the
    /// born-<c>prompt</c> directive and the expected-server pin, so both are deliberate unit content
    /// regardless of what the installing shell exported. <c>prompt</c> WINS over an ambient value
    /// (a refusal exported as <c>deny</c>/<c>allow</c> must not survive into the unit): the flow's
    /// contract is "an app-installed daemon is born prompt", and the gate's identity half re-reads
    /// the expect pin, so a unit without it can never pass a later gated start.
    /// <para>When a profile IS pinned, the ambient <c>KCAP_URL</c> is stripped: URL resolution
    /// outranks profile resolution (ProfileResolver), so a unit that bakes both would resolve the
    /// ambient URL and refuse on the expectation mismatch — the pin must be the sole URL authority.</para></summary>
    internal static Dictionary<string, string> EnsureUnitEnv(
            string? profileName, string serverUrl, IReadOnlyDictionary<string, string> ambient) {
        var env = new Dictionary<string, string>(ambient) {
            ["KCAP_CONSENT_SEED_DEFAULT"] = "prompt",
            ["KCAP_EXPECT_SERVER_URL"]    = serverUrl,
        };
        // Same "explicit pin wins" rule as ServiceEnvironment.Build — only a real profile is pinned.
        if (!string.IsNullOrEmpty(profileName)) {
            env[ProfileOverrides.ProfileVar] = profileName;
            env.Remove(ProfileOverrides.UrlVar);
        }
        return env;
    }

    /// <summary>Start arm of <see cref="Ensure"/>: the gated, app-managed start on launchd (the gate
    /// fires because <see cref="EnsureGateEnv"/> carries the directive), plain elsewhere.</summary>
    async Task<(ServiceEnsureJson, int)> EnsureStart(string? profileName, string state) {
        var serverUrl = await ResolveServerUrlAsync(profileName);
        if (serverUrl is null)
            return (new ServiceEnsureJson(id, state, "start", "refused", null, "no_server_configured"), 1);

        StartGateReason? gateReason = null;
        string? bootRefusalToken = null;
        int exit;
        if (manager is LaunchdServiceManager) {
            var engine = new ServiceVerify(store, root, (LaunchdServiceManager)manager,
                n => DaemonPidProbe.ValidatedPid(store, n), (n, t) => HelloProbe.RunAsync(store, n, time, t),
                time, gateEnv: EnsureGateEnv(profileName, serverUrl));
            exit = await engine.StartVerifiedAsync(id);
            gateReason       = engine.LastGateReason;
            bootRefusalToken = engine.LastBootRefusalToken;
        } else {
            exit = await StartPlain();
        }

        if (exit != 0) return EnsureFailure(exit, gateReason, state, "start", bootRefusalToken: bootRefusalToken);
        return (new ServiceEnsureJson(id, state, "start", "started", Verified: manager is LaunchdServiceManager), 0);
    }

    /// <summary>Gate env for ensure's in-process engine: the directive the app's MutationEnv would
    /// overlay on a child, plus the profile/expect the identity half re-reads. Falls through to the
    /// process env for anything else, so an operator's own KCAP_* exports still apply.</summary>
    static Func<string, string?> EnsureGateEnv(string? profileName, string? serverUrl) => k => k switch {
        "KCAP_CONSENT_SEED_DEFAULT" => "prompt",
        ProfileOverrides.ProfileVar => profileName,
        "KCAP_EXPECT_SERVER_URL"    => serverUrl,
        _                           => Environment.GetEnvironmentVariable(k),
    };

    /// <summary>Shared non-success tail: the verify transaction already emitted its coded token and
    /// <c>start_gate_reason=</c> line; the pure <see cref="EnsureFailureMap"/> derives the JSON's
    /// recovery/reason fields — including the engine's structured viability/boot-refusal reasons —
    /// and the <c>recovery_surface=</c> line is re-emitted when a surface is mapped. The verified
    /// flag matches this run's transaction (true on the launchd arms), and the exit code always
    /// passes through unchanged.</summary>
    (ServiceEnsureJson, int) EnsureFailure(int exit, StartGateReason? gateReason, string state, string action,
            string? viabilityReason = null, string? bootRefusalToken = null, bool? verifiedRun = null) {
        var verified = verifiedRun ?? manager is LaunchdServiceManager;
        var (recovery, reason) = EnsureFailureMap.Map(exit, gateReason, verified, viabilityReason, bootRefusalToken);
        return (new ServiceEnsureJson(id, state, action, "refused", recovery, reason, Verified: verified), exit);
    }

    /// <summary>
    /// UX-evidence-only re-read of the installed unit's baked environment: which profile,
    /// server URL, expectation and consent-seed default it was installed with. Sourced by re-reading the
    /// plist rather than threading it through <see cref="ServiceQuery"/> so the query type stays a pure
    /// lifecycle probe. All four are null when no unit is present or the re-read/parse fails for any
    /// reason (moved/corrupt plist, permissions) — this is evidence for an operator, never load-bearing.
    /// </summary>
    (string? Profile, string? ServerUrl, string? ExpectedServer, string? ConsentSeed)
            UnitEnvEvidence(bool unitPresent) {
        if (!unitPresent) return (null, null, null, null);

        try {
            if (manager.UnitEnvironment(id) is not { } env) return (null, null, null, null);
            env.TryGetValue(ProfileOverrides.ProfileVar, out var profile);
            env.TryGetValue("KCAP_EXPECT_SERVER_URL", out var expectedServer);
            env.TryGetValue("KCAP_CONSENT_SEED_DEFAULT", out var consentSeed);

            var serverUrl = env.TryGetValue(ProfileOverrides.UrlVar, out var bakedUrl)
                ? bakedUrl
                : BakedProfileServerUrl(env, profile, root);

            return (profile, serverUrl, expectedServer, consentSeed);
        } catch {
            return (null, null, null, null);
        }
    }

    /// <summary>The <c>KCAP_URL</c>-absent fallback for <see cref="UnitEnvEvidence"/>: the baked
    /// profile's <c>server_url</c>, read from the baked <c>KCAP_CONFIG_DIR</c> (or the default config
    /// root when none was baked) — null on any ambiguity (no baked profile) or miss.</summary>
    static string? BakedProfileServerUrl(IReadOnlyDictionary<string, string> env, string? profile, ConfigRoot root) {
        if (string.IsNullOrEmpty(profile)) return null;
        try {
            var config = root.Managed.Load().Apply(ConfigMutator.LoadPure(UnitIdentity.ConfigPathFromUnitEnv(env, root)));
            return config.Profiles.TryGetValue(profile, out var p) ? p.ServerUrl : null;
        } catch {
            return null;
        }
    }

    static int Usage() {
        Console.Error.WriteLine("Usage: kcap daemon service <install|uninstall|start|stop|ensure|status|refresh|repoint> [--name N]");
        Console.Error.WriteLine();
        Console.Error.WriteLine("  install [--name N] [--profile P] [--max-agents N] [--no-start] [--replace] [--verify] [--retire ID [--retire-profile P]] [--activate]");
        Console.Error.WriteLine("                          --verify polls readiness/version/ownership and rolls back on failure");
        Console.Error.WriteLine("                          --replace (requires --verify) takes over an existing label/unit/live owner");
        Console.Error.WriteLine("                          --retire ID (requires --replace --verify) also removes unit ID in the same transaction");
        Console.Error.WriteLine("                          --retire-profile P (requires --retire) the profile unit ID must be pinned to");
        Console.Error.WriteLine("                          --activate (requires --replace --verify and KCAP_EXPECT_SERVER_URL) makes the profile active");
        Console.Error.WriteLine("                          --no-start is incompatible with --verify");
        Console.Error.WriteLine("  install --system [...] Windows: install or update kcap-service (one administrator prompt), then hand the daemon to it");
        Console.Error.WriteLine("  uninstall [--name N]   Stop and remove the service unit");
        Console.Error.WriteLine("  uninstall --system     Windows: move the local server and daemon back to Scheduled Tasks, then remove kcap-service (one administrator prompt)");
        Console.Error.WriteLine("  uninstall --under DIR  Remove every unit whose daemon binary is inside DIR");
        Console.Error.WriteLine("  start [--name N] [--verify]   Start the installed service now");
        Console.Error.WriteLine("                          --verify polls readiness/ownership and rolls back on failure");
        Console.Error.WriteLine("  stop [--name N] [--keep-agents]   Stop the running service (stays installed) and end its agents;");
        Console.Error.WriteLine("                          --keep-agents stops them for the next start to relaunch on their sessions");
        Console.Error.WriteLine("  ensure [--name N] [--profile P] [--json]   Install-or-start from a fresh status read");
        Console.Error.WriteLine("                          (bakes the born-prompt consent seed; gate refusals emit recovery_surface=)");
        Console.Error.WriteLine("  status [--name N] [--json]   Show installed/running state (--json for machine-readable output)");
        Console.Error.WriteLine("  refresh                Update installed units to this version's format; a reload resumes the daemon's agents");
        Console.Error.WriteLine("  repoint --from DIR     Point every launchd job or Scheduled Task whose daemon binary is inside DIR at this install's daemon");
        return 1;
    }
}
