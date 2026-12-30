using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.App.Services.Update;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Telemetry.Catalog;
using DynamicData;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// Projects IDaemonClientService.Status/Snapshots + IPauseController.State +
/// AgentActionService.StopsInFlight + IConsentService.PendingCount into the tray's menu model.
/// Constructor-scoped, not WhenActivated: the tray icon exists before any
/// window is shown, so MenuModel must be live from construction, not gated on activation.
public sealed class TrayViewModel : ReactiveObject, IDisposable {
    const string IncompatibleReason = "daemon_incompatible";
    const string UnreachableReason  = "daemon_unreachable";
    const string ConsentCapability  = "consent/1";

    // Neutral wording: the incompatibility classification is a broad heuristic — an unexpected
    // frame can equally mean the APP is the older side — so the UI must not prescribe an upgrade
    // direction.
    const string SkewMessage = "app and daemon are incompatible — make sure both are up to date";

    internal const string RestartPendingSuffix = "update pending";

    readonly IPauseController _pause;
    readonly CompositeDisposable _disposables = new();

    readonly ObservableAsPropertyHelper<TrayMenuModel> _menuModel;
    public TrayMenuModel MenuModel => _menuModel.Value;

    // Parameter is the desired checked value, frozen by the adapter at menu-rebuild time — the
    // click handler never reads NativeMenuItem.IsChecked. Fire-and-forget by design:
    // PauseController itself serializes (single-flight + one queued slot), so the command need
    // not track in-flight state.
    public ReactiveCommand<bool, Unit> TogglePauseCommand { get; }

    // The parameter is a TrayAgentEntry.Key, not a bare agent id — a local and a remote entry can
    // share one id, and the key is what says which was clicked. RequestStop's label/kind come from
    // the entry under that key in the CURRENT MenuModel, not a captured value, so they reflect
    // whatever is rendered at click time. A missing entry (defensive only — cannot happen from a
    // live menu) falls back to a kind that IsProtectedKind treats as protected, fail-safe rather
    // than silently allowing an unforced stop. Fire-and-forget: AgentActionService never throws
    // and tracks its own in-flight state (StopsInFlight below).
    public ReactiveCommand<string, Unit> StopAgentCommand { get; }
    public ReactiveCommand<string, Unit> OpenInWebCommand  { get; }

    // Injected delegates: the tray adapter wires these to real menu items, but the VM owns the
    // commands so tests can assert delegation without a live window/desktop lifetime. No-op
    // defaults serve a caller without the real callbacks.
    public ReactiveCommand<Unit, Unit> OpenMainWindowCommand { get; }
    // The menu's "Open kcap": the window opens as from the icon, and the menu reports the choice.
    public ReactiveCommand<Unit, Unit> OpenKcapCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenLaunchApprovalsCommand { get; }
    public ReactiveCommand<Unit, Unit> QuitCommand { get; }
    public ReactiveCommand<Unit, Unit> QuitAndStopDaemonCommand { get; }

    // The tray menu's "Review pending launches…" target; the coordinator itself
    // filters/marshals the raise, so this command is a plain delegate call, same shape as
    // OpenMainWindowCommand/QuitCommand above.
    public ReactiveCommand<Unit, Unit> ReviewPendingCommand { get; }

    // The tray menu's "Install command-line tool…" target — CreateFromTask, not Create, since
    // ShimOfferCoordinator.RunManualInstallAsync is async; a no-op default serves a caller
    // without one.
    public ReactiveCommand<Unit, Unit> InstallShimCommand { get; }

    // The tray's single update item (check while idle, restart once a package is ready); the
    // coordinator decides which, so this is a plain delegate call like InstallShimCommand.
    public ReactiveCommand<Unit, Unit> UpdateActionCommand { get; }

    // The tray menu's "Finish switching to the app's kcap…" target: CliAdoptionCoordinator.FinishSwitchingAsync.
    public ReactiveCommand<Unit, Unit> FinishSwitchCommand { get; }

    /// <param name="lifecycleAttention">
    /// ILifecycleSurface.Attention repair-affordance text (e.g. a restore-verification failure).
    /// Null (a caller without a live lifecycle controller) means this stream never upgrades the tray state — see Build.
    /// </param>
    /// <param name="shimOfferable">
    /// ShimOfferCoordinator.Offerable — true while the "Install command-line tool…" item should
    /// show. Null (a caller without one) means the item never shows.
    /// </param>
    /// <param name="remote">
    /// The server lane's live-agent summary (an IAgentDirectory, via SummaryFrom below). Null
    /// (a caller without one) keeps ProjectAggregate's verdict identical to Project's.
    /// </param>
    /// <param name="restartPending">
    /// DaemonRestartPendingWatcher.Pending. Null (a caller without one) means the header never carries the
    /// suffix.
    /// </param>
    /// <param name="finishSwitchOffered">
    /// CliAdoptionCoordinator.FinishOffered — true while "Finish switching to the app's kcap…" should show. Null, or
    /// no <paramref name="finishSwitch"/>, means the item never shows.
    /// </param>
    public TrayViewModel(
            IDaemonClientService service, IPauseController pause, AgentActionService actions, IConsentService consent,
            Action? openMainWindow = null, Action? quit = null, Action? openReviewPrompts = null,
            IObservable<string?>? lifecycleAttention = null, IObservable<bool>? shimOfferable = null,
            Func<Task>? installShim = null, IPermissionService? permissions = null,
            IObservable<RemoteTraySummary>? remote = null,
            IObservable<UpdateMenuItem>? updateMenu = null, Func<Task>? updateAction = null,
            IObservable<bool>? restartPending = null, Action? openSettings = null, IObservable<bool>? finishSwitchOffered = null,
            Func<Task>? finishSwitch = null, Action? openLaunchApprovals = null, IObservable<string?>? toolTipHint = null,
            Action? quitAndStopDaemon = null,
            DesktopUsage? usage = null) {
        _pause = pause;
        var used = usage ?? DesktopUsage.Off;
        Action Reported(TrayActionKind action, Action? run) => () => {
            used.TrayAction(action);
            run?.Invoke();
        };
        Func<Task> ReportedAsync(TrayActionKind action, Func<Task>? run) => () => {
            used.TrayAction(action);
            return run?.Invoke() ?? Task.CompletedTask;
        };

        TogglePauseCommand = ReactiveCommand.Create<bool>(paused => {
            used.TrayAction(paused ? TrayActionKind.PauseLaunches : TrayActionKind.ResumeLaunches);
            pause.RequestToggle(paused);
        });
        StopAgentCommand = ReactiveCommand.Create<string>(key => {
            if (ParseKey(key) is not { } clicked) return;
            used.TrayAction(TrayActionKind.StopAgent);
            var entry = EntryFor(key);
            actions.RequestStop(clicked.Id, entry?.Label ?? clicked.Id, entry?.Kind ?? "", clicked.Origin);
        });
        // Same origin dispatch as StopAgentCommand above: a remote entry's URL is the app's own
        // server, never the local daemon's snapshot — see AgentActionService.OpenInWebRemote.
        OpenInWebCommand = ReactiveCommand.Create<string>(key => {
            if (ParseKey(key) is not { } clicked) return;
            used.TrayAction(TrayActionKind.OpenInWeb);
            if (clicked.Origin == AgentOrigin.Remote) actions.OpenInWebRemote(clicked.Id);
            else actions.OpenInWeb(clicked.Id);
        });
        OpenMainWindowCommand = ReactiveCommand.Create(openMainWindow ?? (() => { }));
        OpenKcapCommand = ReactiveCommand.Create(Reported(TrayActionKind.OpenKcap, openMainWindow));
        OpenSettingsCommand = ReactiveCommand.Create(Reported(TrayActionKind.Settings, openSettings), Observable.Return(openSettings is not null))
            .DisposeWith(_disposables);
        OpenLaunchApprovalsCommand = ReactiveCommand.Create(Reported(TrayActionKind.LaunchApprovals, openLaunchApprovals),
                Observable.Return(openLaunchApprovals is not null))
            .DisposeWith(_disposables);
        QuitCommand = ReactiveCommand.Create(Reported(TrayActionKind.Quit, quit));
        QuitAndStopDaemonCommand = ReactiveCommand.Create(Reported(TrayActionKind.QuitAndStopDaemon, quitAndStopDaemon));
        ReviewPendingCommand = ReactiveCommand.Create(Reported(TrayActionKind.ReviewPending, openReviewPrompts));
        InstallShimCommand = ReactiveCommand.CreateFromTask(ReportedAsync(TrayActionKind.InstallCli, installShim));
        UpdateActionCommand = ReactiveCommand.CreateFromTask(() => ReportedAsync(
            MenuModel.UpdateItemLabel == UpdateCoordinator.CheckLabel ? TrayActionKind.CheckUpdates : TrayActionKind.RestartToUpdate,
            updateAction)());
        FinishSwitchCommand = ReactiveCommand.CreateFromTask(ReportedAsync(TrayActionKind.FinishSwitching, finishSwitch));

        var snapshots = service.Snapshots
            .Select(s => (DaemonStatusDto?)s)
            .StartWith((DaemonStatusDto?)null);

        // consent.PendingCount is DynamicData's CountChanged, which seeds the current count on
        // subscribe — deliberately NOT StartWith(0)'d, which would inject a spurious extra 0
        // ahead of that seed and could flicker Attention at startup. A null
        // lifecycleAttention (no live lifecycle controller) becomes Observable.Return(null): it
        // emits synchronously on subscribe and then completes, which is exactly the seed
        // CombineLatest needs — Rx.CombineLatest only completes once EVERY source has, so a
        // completed source just freezes at its last (here: only) value forever. A null permissions
        // service (no live IPermissionService) uses the same Observable.Return shape for its summary.
        var attention = lifecycleAttention ?? Observable.Return((string?)null);
        var shim = shimOfferable ?? Observable.Return(false);
        var pendingSummary = permissions?.Summary ?? Observable.Return(default(PendingSummary));
        var remoteSummary = remote ?? Observable.Return(default(RemoteTraySummary));
        var projected = service.Status.CombineLatest(snapshots, pause.State.DistinctUntilChanged(), actions.StopsInFlight, consent.PendingCount, attention, pendingSummary, remoteSummary,
            (status, snap, pauseState, inFlight, pending, lifecycleMsg, summary, remoteFeed) =>
                Build(service.DaemonName, status, snap, pauseState, inFlight, pending, lifecycleMsg, summary, remoteFeed));

        // Kept out of Build: it never affects TrayState/Header/Agents/Pause.
        var withShim = projected.CombineLatest(shim, (model, visible) => model with { ShimInstallVisible = visible });
        var finish = finishSwitch is null ? Observable.Return(false) : finishSwitchOffered ?? Observable.Return(false);
        var withFinish = withShim.CombineLatest(finish, (model, visible) => model with { FinishSwitchVisible = visible });

        // Same shape as the shim item. Null is Observable.Return(hidden), which seeds and
        // completes like the sources above.
        var update = updateMenu ?? Observable.Return(new UpdateMenuItem(false, ""));
        var withUpdate = withFinish.CombineLatest(update, (model, item) => model with { UpdateItemLabel = item.Visible ? item.Label : null });

        // The daemon's own queued restart-after-update, shown only while attached to it: a
        // marker left by a daemon we cannot reach says nothing about the header's subject.
        var pendingWhileConnected = service.Status
            .CombineLatest(restartPending ?? Observable.Return(false), (status, pending) => pending && status.State == AttachState.Connected);
        var withRestartPending = withUpdate.CombineLatest(pendingWhileConnected,
            (model, pending) => pending ? model with { Header = $"{model.Header} · {RestartPendingSuffix}" } : model)
            .CombineLatest(toolTipHint ?? Observable.Return((string?)null), (model, hint) => model with { ToolTipHint = hint });

        // Status, snapshots (seeded above), pause.State, consent.PendingCount, attention,
        // pendingSummary, remoteSummary, shim, finish, update, and restartPending are all replay-1-shaped
        // (seed on subscribe), so CombineLatest emits synchronously on subscribe — captured here
        // as the OAPH's initial value so MenuModel is never default(TrayMenuModel) (null) before
        // RxSchedulers.MainThreadScheduler delivers the ObserveOn'd copy below. The
        // synchronous-emission assumption rests on IPauseController.State's,
        // IConsentService.PendingCount's, IPermissionService.Summary's, and SummaryFrom's
        // documented replay-on-subscribe contracts, which a future implementation could violate —
        // defended below rather than left to surface as an unexplained NRE on first MenuModel access.
        TrayMenuModel? seed = null;
        using (withRestartPending.Subscribe(v => seed = v)) { }

        _menuModel = withRestartPending
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .ToProperty(this, x => x.MenuModel, seed ?? throw new InvalidOperationException(
                "IPauseController.State, IConsentService.PendingCount, and IPermissionService.Summary must replay a value on subscribe."))
            .DisposeWith(_disposables);

        // Edge-triggered passive refresh: fired once on the attach-state transition INTO
        // Connected, not on every snapshot/state emission that follows — so the toggle is
        // usually verified before the FIRST menu open instead of waiting for the adapter's
        // NeedsUpdate kick on the second. DistinctUntilChanged means a later Connected push with
        // no real state change (or a snapshot-only update) is a no-op here; the refresh path
        // itself drops a redundant refresh while busy, so this can never race the
        // NeedsUpdate-triggered one.
        service.Status
            .Select(s => s.State)
            .DistinctUntilChanged()
            .Where(state => state == AttachState.Connected)
            .Subscribe(_ => pause.RequestRefresh())
            .DisposeWith(_disposables);
    }

    TrayAgentEntry? EntryFor(string key) => MenuModel.Agents.FirstOrDefault(a => a.Key == key);

    /// The lane and agent a TrayAgentEntry.Key names. The entry can leave the model between the
    /// rebuild that rendered it and the click, so the lane is read from the key rather than from
    /// the entry: defaulting it would send a remote row's stop to the local socket, which on a
    /// same-id pair is a different agent. Null for anything that is not a key, which acts on nothing.
    static (AgentOrigin Origin, string Id)? ParseKey(string key) {
        var split = key.IndexOf(':');
        if (split <= 0 || split == key.Length - 1) return null;
        AgentOrigin? origin = key[..split] switch {
            nameof(AgentOrigin.Local) => AgentOrigin.Local,
            nameof(AgentOrigin.Remote) => AgentOrigin.Remote,
            _ => null,
        };
        return origin is { } lane ? (lane, key[(split + 1)..]) : null;
    }

    /// IPauseController owns the drop-while-busy rule.
    public void RequestPauseRefresh() => _pause.RequestRefresh();

    public void Dispose() => _disposables.Dispose();

    static TrayMenuModel Build(
            string daemonName, AttachStatus status, DaemonStatusDto? snap, PauseState pauseState,
            IReadOnlySet<string> stopsInFlight, int pendingConsent, string? lifecycleAttention, PendingSummary pendingSummary,
            RemoteTraySummary remote) {
        remote = WithoutSteeredHere(remote, status, snap);
        var (state, count) = ProjectAggregate(status, snap, remote);
        var baseState = state; // the connection/agent-count verdict, before either upgrade below

        // Only a live lane can assert pending attention. Connection trouble keeps precedence,
        // and the badge always counts running agents.
        var usageLimits = status.State == AttachState.Connected && snap is not null
            ? snap.Agents.Count(a => a.Status == "Running" && UsageLimitNoticeDto.IsQuestion(a.UsageLimit))
            : 0;
        var terminalDialogs = status.State == AttachState.Connected && snap is not null
            ? snap.Agents.Count(a => a is { Status: "Running", TerminalDialog: not null } && !UsageLimitNoticeDto.IsQuestion(a.UsageLimit))
            : 0;
        var pendingAttention = ((status.State == AttachState.Connected && (pendingConsent > 0 || pendingSummary.LocalCount > 0 || usageLimits > 0 || terminalDialogs > 0))
            || (remote.LaneConnected && (pendingSummary.ServerCount > 0 || remote.SessionsNeedingAttention > 0)))
            && baseState is TrayState.Idle or TrayState.Running;
        if (pendingAttention) state = TrayState.Attention;

        // A lifecycle attention message (e.g. a restore-verification failure, an orphan label
        // repair affordance) only ever upgrades a state that is genuinely fine (Idle/Running),
        // judged against baseState — never a state a connection-trouble mapping already set.
        // Judging against the live `state` instead would let a stale, unrelated repair-affordance
        // line replace the connection text in the header (e.g. "reconnecting to server"). When
        // active it also wins the header body over pendingAttention's generic text in HeaderText
        // — both are judged off the same baseState, so either or both can be active.
        var lifecycleAttentionActive = !string.IsNullOrEmpty(lifecycleAttention)
            && baseState is TrayState.Idle or TrayState.Running;
        if (lifecycleAttentionActive) state = TrayState.Attention;

        return new TrayMenuModel(
            state, count,
            HeaderText(daemonName, status, snap, state, count, pendingAttention, pendingConsent,
                lifecycleAttentionActive ? lifecycleAttention : null, pendingSummary, remote.SessionsNeedingAttention, usageLimits, terminalDialogs),
            BuildEntries(status, snap, stopsInFlight, remote), BuildPause(status, pauseState), pendingConsent);
    }

    /// The local daemon's entry stands for a session it steers; the registry's row for the same agent is not a second
    /// session waiting. Attached ids are the daemon's own on both lanes, so only an attached entry is matched by id:
    /// a hosted agent with the same id elsewhere is a different agent.
    static RemoteTraySummary WithoutSteeredHere(RemoteTraySummary remote, AttachStatus status, DaemonStatusDto? snap) {
        if (status.State != AttachState.Connected || snap is null || remote.AttentionEntries is not { Count: > 0 } entries) return remote;
        var steered = snap.Agents.Where(a => a is { Kind: AgentActionService.AttachedKind, Status: "Starting" or "Running" })
            .Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        if (steered.Count == 0) return remote;
        var kept = entries.Where(e => !(e.Kind == AgentActionService.AttachedKind && steered.Contains(e.Id))).ToList();
        return kept.Count == entries.Count ? remote : remote with { SessionsNeedingAttention = kept.Count, AttentionEntries = kept };
    }

    /// Pure mapping, precedence top-down.
    internal static (TrayState State, int Count) Project(AttachStatus status, DaemonStatusDto? snap) {
        if (status.State == AttachState.Unreachable) {
            // daemon_unreachable → Stopped; an expected restart or a starting daemon reads as connecting.
            // daemon_incompatible and any other reason collapse to Attention — the header distinguishes them (HeaderText).
            return status.Reason switch {
                UnreachableReason => (TrayState.Stopped, 0),
                ExpectedDaemonRestart.Reason or ExpectedDaemonRestart.StartingReason => (TrayState.Connecting, 0),
                _ => (TrayState.Attention, 0),
            };
        }

        if (status.State == AttachState.Connecting) return (TrayState.Connecting, 0);

        // Connected. Defensive only (cannot happen per the client pin): no snapshot yet.
        if (snap is null) return (TrayState.Connecting, 0);

        var connection = snap.Daemon.Connection;
        if (connection == "connecting") return (TrayState.Connecting, 0);
        if (connection is "reconnecting" or "disconnected") return (TrayState.Attention, 0);

        if (connection == "connected") {
            var active = snap.Daemon.ActiveAgents;
            return active switch {
                < 0 => (TrayState.Attention, 0),        // malformed count
                0   => (TrayState.Idle, 0),
                _   => (TrayState.Running, active),
            };
        }

        return (TrayState.Attention, 0); // unrecognized connection value
    }

    /// Layers the server lane's live count onto Project's local verdict: a local Stopped or Idle
    /// row is only the whole story when the remote lane has nothing running, so either upgrades
    /// to Running with the combined count once the lane is actually connected and has something
    /// running — a stale lane's last-known count is not evidence anything is running now. Never
    /// touches a local Attention or Connecting verdict — a remote-only problem is not surfaced as
    /// Attention here.
    internal static (TrayState State, int Count) ProjectAggregate(
            AttachStatus status, DaemonStatusDto? snap, RemoteTraySummary remote) {
        var (state, count) = Project(status, snap);
        var total = count + remote.RemoteLiveAgents;
        if (state is TrayState.Stopped or TrayState.Idle && remote is { LaneConnected: true, RemoteLiveAgents: > 0 })
            return (TrayState.Running, total);
        if (state is TrayState.Running) return (TrayState.Running, total);
        return (state, count);
    }

    /// RemoteStale wraps a replay-1 lane status, so it alone would emit synchronously — but
    /// Rows.Connect() emits nothing on subscribe while the cache is still empty (no edit has ever
    /// run to replay), so an all-local-agents startup would leave this combined stream silent.
    /// StartWith supplies the missing seed, matching the ctor's synchronous-seed requirement.
    /// sessionsWithAttention names the remote SESSION ids (not agent ids) the owner has been
    /// asked to attend to — null (a caller with no such feed) means no remote row ever carries
    /// attention.
    internal static IObservable<RemoteTraySummary> SummaryFrom(
            IAgentDirectory directory, IObservable<IReadOnlySet<string>>? sessionsWithAttention = null) {
        var attention = sessionsWithAttention ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty);
        var remoteRows = directory.Rows.Connect()
            .Filter(r => r is { Origin: AgentOrigin.Remote, Status: "Starting" or "Running" or "Idle" })
            .QueryWhenChanged(q => (IReadOnlyList<AgentRow>)q.Items.ToList())
            .StartWith((IReadOnlyList<AgentRow>)[]);
        var laneConnected = directory.RemoteStale.Select(stale => !stale);
        return remoteRows.CombineLatest(laneConnected, attention, (rows, connected, sessions) => {
            var entries = rows.Where(r => r.SessionId is { } sid && sessions.Contains(sid))
                .Select(r => new TrayAgentEntry(r.Id,
                    $"{r.Title ?? r.Vendor} · {(r.IsAttached ? AttachedAgentCopy.SteeredSession : $"on {r.MachineBadge}")}", r.Kind,
                    StopEnabled: AgentViewerAccess.From(r.ViewerRights).CanPressKeys, AgentOrigin.Remote))
                .ToList();
            // An attached agent runs where its owner started it, not on a daemon: the local daemon already counts the ones
            // this machine steers, and another machine's is no agent running anywhere.
            return new RemoteTraySummary(rows.Count(r => !r.IsAttached), connected, entries.Count, entries);
        });
    }

    static string HeaderText(
            string daemonName, AttachStatus status, DaemonStatusDto? snap, TrayState state, int count,
            bool pendingAttention, int pendingConsent, string? lifecycleAttentionText, PendingSummary pendingSummary,
            int remoteSessionsNeedingAttention, int usageLimits, int terminalDialogs) {
        if (state == TrayState.Attention && status is { State: AttachState.Unreachable, Reason: IncompatibleReason })
            return SkewMessage; // no daemon-name prefix

        if (lifecycleAttentionText is not null) return $"{daemonName}: {lifecycleAttentionText}";

        // Running while the local daemon itself is Unreachable means the count is entirely the
        // remote lane's (ProjectAggregate only reaches Running from Stopped via a live remote
        // lane) — "not running" stays true of THIS machine, so the header says so instead of
        // claiming a local connection that isn't there.
        var body = pendingAttention
            ? PendingBody(pendingSummary, pendingConsent, remoteSessionsNeedingAttention, usageLimits, terminalDialogs)
            : state switch {
                TrayState.Stopped    => "not running",
                TrayState.Connecting => status.Reason switch {
                    ExpectedDaemonRestart.Reason => "restarting…",
                    ExpectedDaemonRestart.StartingReason => "starting…",
                    _ => "connecting…",
                },
                TrayState.Idle       => "connected — no agents",
                TrayState.Running    => status.State == AttachState.Unreachable
                    ? $"not running — {count} agent(s) on other machines"
                    : $"connected — {count} agent(s) running",
                TrayState.Attention  => AttentionBody(status, snap),
                _                    => "needs attention",
            };
        return $"{daemonName}: {body}";
    }

    static string PendingBody(PendingSummary summary, int consent, int remoteSessionsNeedingAttention, int usageLimits, int terminalDialogs) {
        var parts = new List<string>(6);
        if (usageLimits > 0) parts.Add($"{usageLimits} usage limit{(usageLimits == 1 ? "" : "s")}");
        if (terminalDialogs > 0) parts.Add($"{terminalDialogs} terminal dialog{(terminalDialogs == 1 ? "" : "s")} waiting");
        if (summary.Questions > 0) parts.Add($"{summary.Questions} question{(summary.Questions == 1 ? "" : "s")} waiting");
        if (summary.Permissions > 0) parts.Add($"{summary.Permissions} permission request{(summary.Permissions == 1 ? "" : "s")} waiting");
        if (consent > 0) parts.Add($"{consent} launch{(consent == 1 ? "" : "es")} awaiting approval");
        if (remoteSessionsNeedingAttention > 0)
            parts.Add($"{remoteSessionsNeedingAttention} remote session{(remoteSessionsNeedingAttention == 1 ? "" : "s")} waiting");
        return string.Join(", ", parts);
    }

    // kcap login signs in whichever profile it resolves, so the variable that names one goes first.
    // Quoted for the shell and scoped to the one command: the user's own shell keeps whatever profile
    // it had. PowerShell has no per-command environment, so the login runs in a child PowerShell.
    internal static string LoginHint(string profile) => LoginHint(profile, OperatingSystem.IsWindows());

    internal static string LoginHint(string profile, bool windows) {
        if (!windows) return $"run KCAP_PROFILE='{profile.Replace("'", "'\\''")}' kcap login";

        var inner = $"$env:KCAP_PROFILE='{PowerShellQuoted(profile)}'; kcap login";
        return $"in PowerShell, run powershell -NoProfile -Command '{PowerShellQuoted(inner)}'";
    }

    // PowerShell ends a single-quoted string at any of these, not only at ', and each is escaped by doubling.
    static string PowerShellQuoted(string text) =>
        string.Concat(text.Select(c => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B' ? $"{c}{c}" : c.ToString()));

    // A malformed count, an unrecognized connection value and an unrecognized unreachable reason
    // share the neutral fallback; reconnecting and disconnected get their own copy.
    static string AttentionBody(AttachStatus status, DaemonStatusDto? snap) {
        if (status.State == AttachState.Connected && snap is not null) {
            if (snap.Daemon is { Credential: not null } daemon && daemon.Connection != "connected")
                return daemon.Profile is { Length: > 0 } profile ? $"signed out of {profile}: {LoginHint(profile)}" : "signed out";

            return snap.Daemon.Connection switch {
                "reconnecting" => "reconnecting to server",
                "disconnected" => "disconnected from server",
                _              => "needs attention",
            };
        }
        return "needs attention";
    }

    // Local entries need a Connected local socket AND a snapshot — the daemon's own upstream link
    // status does not hide them once both hold, since the snapshot's Agents array is still the
    // app's local truth regardless of that link's state. Remote entries are appended regardless
    // of the LOCAL daemon's own status — a remote prompt still needs the owner's attention with
    // the local daemon stopped — and carry the same in-flight gate as a local entry, recomputed
    // here since SummaryFrom has no StopsInFlight.
    static IReadOnlyList<TrayAgentEntry> BuildEntries(
            AttachStatus status, DaemonStatusDto? snap, IReadOnlySet<string> stopsInFlight, RemoteTraySummary remote) {
        IEnumerable<TrayAgentEntry> local = status.State != AttachState.Connected || snap is null
            ? []
            : snap.Agents
                .Where(a => a.Status is "Starting" or "Running")
                .OrderBy(a => a.CreatedAt)
                .ThenBy(a => a.Id, StringComparer.Ordinal)
                .Select(a => new TrayAgentEntry(
                    a.Id, Label(a), a.Kind,
                    StopEnabled: !stopsInFlight.Contains(AgentActionService.StopKey(AgentOrigin.Local, a.Id))));

        var remoteEntries = (remote.AttentionEntries ?? [])
            .Select(e => e with { StopEnabled = e.StopEnabled && !stopsInFlight.Contains(e.Key) });

        return [.. local, .. remoteEntries];
    }

    static string Label(AgentStatusDto agent) {
        var line = agent.Kind == AgentActionService.AttachedKind
            ? AttachedAgentCopy.SteeredSession
            : $"{agent.Kind} · {agent.Vendor} · {RepoLabel.Leaf(agent.RepoPath)}";
        if (UsageLimitNoticeDto.IsQuestion(agent.UsageLimit)) line = $"{line} · usage limit";

        // A native menu row cannot ellipsize itself, so the title is cut before the separator.
        return agent.Title is null ? line
            : agent.Title.Length > 40 ? $"{agent.Title[..39]}… · {line}"
            : $"{agent.Title} · {line}";
    }

    static TrayPauseItem BuildPause(AttachStatus status, PauseState pauseState) {
        var connected = status.State == AttachState.Connected;
        var hasCapability = status.Capabilities?.Contains(ConsentCapability) ?? false;
        var enabled = connected && hasCapability && pauseState is { Verified: true, Busy: false };
        return new TrayPauseItem(enabled, pauseState.Checked);
    }
}
