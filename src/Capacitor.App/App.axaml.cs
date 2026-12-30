using Capacitor.Cli.Core.Harness.GrokBot;
using DynamicData;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Capacitor.App.Platform;
using Capacitor.App.Services;
using Capacitor.App.Services.Composer;
using Capacitor.App.Services.Inbox;
using Capacitor.App.Services.CliAdoption;
using Capacitor.App.Services.LocalSetup;
using Capacitor.App.Services.Mutation;
using Capacitor.App.Services.Notifications;
using Capacitor.App.Services.Onboarding;
using Capacitor.App.Services.Update;
using Capacitor.Cli.Core.Install;
using Capacitor.App.ProgressiveDisclosure;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Inbox;
using Capacitor.App.ViewModels.NextWork;
using Capacitor.App.ViewModels.Onboarding;
using Capacitor.App.ViewModels.Pages;
using Capacitor.App.ViewModels.Pages.SessionsPage;
using Capacitor.App.ViewModels.Pages.WorkItemPage;
using Capacitor.App.ViewModels.Pages.WorkItemsPage;
using ReactiveUI.Reactive;
using Capacitor.App.Views;
using Capacitor.App.Views.Inbox;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests.Readers;
using Capacitor.Cli.Core.PullRequests.Readers.GitHubCli;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Core.Setup.Intelligence;
using Capacitor.Remote.Models;
using Capacitor.Cli.Core.Harness;
using Microsoft.Extensions.DependencyInjection;
using Capacitor.App.Platform.Linux;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App;

public partial class App : Application {
    // Allows the rename transaction's 100s budget plus CLI discovery and evidence checks to settle.
    static readonly TimeSpan QuiesceShutdownCap = TimeSpan.FromSeconds(150);

    // One socket dial's bound inside DaemonMutationLane's own confirmation polling (its
    // DetachedPollInterval is 1s) — short enough that a handful of polls still fit inside the
    // lane's 10s DetachedConfirmWindow.
    static readonly TimeSpan OneShotProbeTimeout = TimeSpan.FromSeconds(2);
    static readonly TimeSpan UninstallTerminalPathTimeout = TimeSpan.FromSeconds(2);

    // Linked to the app's shutdown sequence below; the token StartDaemonCommand's WAIT is built
    // against — never CancellationToken.None, or an unbounded wait would survive app exit.
    readonly CancellationTokenSource _shutdown = new();

    // The app's one read of KCAP_DAEMONS_DIR.
    readonly DaemonStore _daemonStore = DaemonStore.FromEnvironment();

    // And its one read of KCAP_CONFIG_DIR, besides Program's for the crash log.
    readonly ConfigRoot _config = ConfigRoot.FromEnvironment();
    AppUpdateSettings UpdateSettings => field ??= new AppUpdateSettings(_config, Environment.GetEnvironmentVariable);

    // And its one read of KCAP_URL / KCAP_PROFILE.
    readonly ProfileOverrides _serverEnv  = ProfileOverrides.FromEnvironment();
    readonly MachineAuth      _machineEnv = MachineAuth.FromEnvironment();
    readonly AuthEndpoints    _endpoints  = AuthEndpoints.FromEnvironment();
    readonly UserHome   _userHome = UserHome.FromEnvironment();

    LifecycleLog LifecycleLog => field ??= new LifecycleLog(_config, _time, _userHome.Path,
        closed: () => _uninstalling || _uninstallMode is not null);
    StartupMarks StartupMarks => field ??= new StartupMarks(LifecycleLog, _time, StartupMarks.CurrentProcessStart());
    TimeSpan? _windowBuild;

    // The update this launch finishes, once StartAsync has taken its record; null on an ordinary launch.
    AppUpdateTransition? _postUpdate;
    DateTimeOffset _startedAt;

    // And its one read of KCAP_LOCAL_ROOT. The registry under it is read again at each resolution:
    // the wizard can create an installation while the app runs.
    readonly LocalRoot _localRoot = LocalRoot.FromEnvironment(UserHome.FromEnvironment());

    // The app's one clock, named here because App is the composition root. A field initializer
    // cannot read another instance field, so the fields below name it again rather than take it.
    readonly TimeProvider _time = TimeProvider.System;

    /// The app's own facade, labelled <c>desktop</c>. The CLI children it spawns stay silent under
    /// <c>KCAP_APP_SPAWN_NO_TELEMETRY</c>, so a desktop step is never also counted as a CLI one.
    readonly CliTelemetry _telemetry;

    readonly DesktopUsage _usage;

    /// The one-time disclosure, shared by the wizard and the main window so acknowledging it in one
    /// hides it in both.
    readonly UsageDataNotice _usageNotice;

    /// Process-lifetime rather than per wizard run — a provisioning poll can outlive the window that
    /// started it, and this client degrades a transport failure but not a disposed handler. What it
    /// holds, and why it holds only that, is <see cref="AppHttpServices.AddAppForeignHttp"/>.
    readonly ServiceProvider _foreignHttp;

    // The app's one store over app-state.json. Its lock is per instance, so a second store lets
    // two read-modify-write cycles interleave and drop an update.
    readonly AppStateStore _appState;
    ChatReadingPositions? _chatReadingPositions;

    readonly UiScaleSetting _uiScale;
    readonly string? _openingDesktopColorScheme;
    readonly IReadOnlyDictionary<string, string>? _openingDesktopAppearance;
    DesktopColorSchemeSettings? _colorScheme;
    DesktopAppearanceSettings? _desktopAppearance;
    CompositeDisposable? _appearanceSubscription;
    ChatMarksFiles? _chatMarksFiles;
    readonly ProgressiveDisclosurePreferences? _progressiveDisclosure;
    readonly BetaUpdatesSetting _betaUpdates;
    // The constructor's read of app-state.json, handed to the first main window and then dropped:
    // a later window must read what the earlier one saved.
    AppState? _startupState;

    // Set only in a copy started to uninstall; nothing of the normal app is built in it.
    readonly UninstallMode? _uninstallMode = Program.Uninstall;
    UninstallRunViewModel? _uninstallRun;

    /// <summary>The machines a local edition bundle is built for, as the CLI's preflight decides it.</summary>
    static bool LocalEditionSupported =>
        LocalBundleTargets.Has(UpdateFeed.Channel(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture));

    public App() {
        // About opens Settings → About, the one About surface; the platform's own About covers the
        // time before a profile can open Settings.
        Action? platformAbout = OperatingSystem.IsMacOS() ? AppKitMenus.ShowAboutPanel
            : OperatingSystem.IsWindows() ? () => _coordinator?.Window?.ShowAbout()
            : null;
        _appMenu = new AppMenu(platformAbout is null ? null : () => {
            if (_openAboutSettings is { } open) open();
            else platformAbout();
        });
        // A live facade creates the device id and the spool under the config root being removed.
        var telemetryProfile = DesktopTelemetryProfile.Resolve(_config, _serverEnv, _localRoot);
        _telemetry   = CliTelemetry.Start(
            DesktopTelemetry(_uninstallMode, _endpoints.SignupUrl,
                UsageDataEdition.ForDesktop(_config, _localRoot, LocalEditionSupported), telemetryProfile),
            _config, _time);
        _usageNotice = new UsageDataNotice(_telemetry, _config);
        _usage       = new DesktopUsage(_telemetry);
        _foreignHttp = new ServiceCollection().AddAppForeignHttp(_config, _serverEnv).BuildValidated();
        if (_telemetry.Enabled || _telemetry.Paused)
            _telemetry.AddSharedProperty("logged_in", TelemetryLoggedInAsync(telemetryProfile).GetAwaiter().GetResult());
#pragma warning disable RS0030 // the one store the ban points every other site at
        _appState = new AppStateStore(_config.Path("app-state.json"));
#pragma warning restore RS0030
        var state = _appState.LoadAsync().GetAwaiter().GetResult();
        _openingDesktopColorScheme = state.DesktopColorScheme;
        _openingDesktopAppearance = state.DesktopAppearance;
        _uiScale = UiScaleSetting.From(_appState, state);
        SecondaryWindowScale.Install(_uiScale);
        _betaUpdates = BetaUpdatesSetting.From(_appState, state);
        _progressiveDisclosure = state.ProgressiveDisclosure;
        _startupState = state;
    }

    internal static TelemetryStartup DesktopTelemetry(
            UninstallMode? uninstall, string signupUrl, UnsavedConsent unsaved = UnsavedConsent.Share,
            DesktopTelemetryProfile? profile = null) {
        profile ??= DesktopTelemetryProfile.Default;

        return TelemetryStartup.ForDesktopApp(profile.ServerUrl, signupUrl, unsaved, profile.Endpoint, profile.Edition)
            with { Suppressed = uninstall is not null, ProfileName = profile.ProfileName };
    }

    /// The authenticated lanes. They cannot join <see cref="_foreignHttp"/>: their handlers need a
    /// resolved server, and the app starts before a profile has named one. Process-lifetime for the
    /// same reason that one is — what draws from it outlives any single window.
    ServiceProvider? _serverHttp;

    ServiceProvider? ServerLane(ProfileContext? profiles) {
        if (profiles?.Resolution.ServerUrl is not { Length: > 0 } url) return null;

        return _serverHttp ??= new ServiceCollection()
            .AddSingleton(_config)
            .AddSingleton(profiles)
            .AddSingleton(new CapacitorServer(url, _config, profiles, _localRoot))
            .AddCapacitorHttp(_serverEnv, _machineEnv)
            .BuildValidated();
    }

    ICapacitorHttpClient? ServerHttp(ProfileContext? profiles) => ServerLane(profiles)?.GetRequiredService<ICapacitorHttpClient>();

    ICredentialSource? ServerCredentials(ProfileContext? profiles) => ServerLane(profiles)?.GetRequiredService<ICredentialSource>();

    // And its one read of KCAP_APP_PTY_DUMP: a file every terminal feed frame is appended to as
    // received, with sizes and attaches in a sibling .events file.
    static readonly string? PtyDumpPath = Environment.GetEnvironmentVariable("KCAP_APP_PTY_DUMP");

    // Both are app-lifetime and BOTH exist before any graph does: OnShutdownRequested latches and
    // drains them whether or not StartAsync ever got as far as building a window. The gate
    // is shared by every MainWindowViewModel the coordinator builds — including one built between
    // the two shutdown passes, which is the case a per-window latch cannot cover.
    readonly NavigationGate _navigation = new();
    readonly WorkspaceTeardownTracker _workspaceTeardown = new(
        TimeProvider.System,
        (context, ex) => Console.Error.WriteLine($"kcap app: {context} failed: {ex}"));
    // Constructed FIRST (before any other graph object) in StartAsync and disposed LAST — every
    // daemon mutation in the app runs through it, so nothing that might still call RunAsync can outlive it.
    DaemonMutationLane? _lane;
    DaemonClientService? _service; // concrete type: IAsyncDisposable is not on the interface
    // Started before _service.Start() begins pumping, and disposed before _service: it subscribes
    // to _service's streams.
    DaemonLifecycleController? _lifecycle;
    // No disposal needed — it holds no subscription, only a one-shot await chain that cancelling
    // _shutdown stops.
    ShimOfferCoordinator? _shimOffer;
    // The wizard's PATH link, which can outlive the wizard; the shim offer waits on it.
    Task<string?> _wizardPathLink = Task.FromResult<string?>(null);
    // Built before the graph, whose shim offer waits for its first look.
    CliAdoptionCoordinator? _adoption;
    // The daemon the takeover moves onto the bundle, once the graph has one.
    AdoptionDaemon? _adoptionDaemon;
    ILifecycleSurface? _lifecycleSurface;
    // The main window's notifier while that window is on screen; the takeover's notices wait for it.
    readonly BehaviorSubject<IAppNotifier?> _noticeWindow = new(null);
    // No disposal needed — its Status subscription dies with _service's own subject disposal below.
    ConsentFlipCoordinator? _consentFlip;
    // Inert outside a packed bundle (CreateUpdater degrades a construction failure the same way);
    // replaced by CreateUpdater in StartAsync before any graph exists.
    IAppUpdater _updater = InertAppUpdater.Instance;
    // No disposal needed — its schedule loop exits on _shutdown; ApplyPendingOnExit is called
    // explicitly at shutdown rather than through Dispose.
    UpdateCoordinator? _updates;
    IDisposable? _updateCheckSubscription;
    UpdateCheckWindow? _updateCheckWindow;
    QuitAndStopDaemonWindow? _quitAndStopDaemonWindow;
    bool _updateCheckHidden;
    UpdateCheckProgress? _updateCheckProgress;
    // Assigned by StartAsync's success path only; every one is still null on a startup failure
    // (and cleared again by the catch, which disposes whatever had been built). Teardown —
    // shutdown and startup-failure alike — disposes them in reverse creation order, tray icon
    // first, so a quit never strands a dead icon in the menu bar.
    MainWindowCoordinator? _coordinator;
    ChatViewWarmup? _chatWarmup;
    PauseController? _pause;
    ConsentService? _consent;
    PermissionService? _permissions;
    AccountsService? _accounts;
    IObservable<DateTimeOffset>? _usageClock;
    NotificationSettingsService? _notificationSettings;
    IDesktopNotificationSink? _notificationSink;
    IDesktopNotificationAccess? _notificationAccess;
    CloseToTrayHint? _closeToTrayHint;
    IDisposable? _notificationAccessPrompt;
    IDisposable? _notificationBadgeSubscription;
    DesktopWindowLifecycle? _windowLifecycle;
    DesktopNotificationCoordinator? _desktopNotifications;
    readonly Subject<string?> _viewedAgent = new();
    readonly Subject<Unit> _experimentalSaved = new();
    // kcap:// links from the launch, a later launch and the operating system, held until the main window can open them.
    readonly HeldLinks _appLinks = new();
    Action<string>? _appLinksDuringSetup;
    /// Sessions with a workspace open in the main window; notification leases establish access
    /// to every session, so established access alone does not mean open.
    readonly BehaviorSubject<IReadOnlySet<string>> _openSessions = new(FrozenSet<string>.Empty);
    SessionAccessLeases? _notificationSessions;
    // The server lane's half of the permission graph. Disposed as a group with _permissions: the
    // feed and the tracker first (both push into the cache and hold timers), the access service
    // last, since its transitions are what the feed subscribes to.
    ServerPermissionFeed? _permissionFeed;
    SessionAttentionTracker? _attention;
    HandoffDrafts? _handoffDrafts;
    SessionRunActivity? _commands;
    SessionAccessService? _sessionAccess;
    RemoteTranscriptCache? _remoteTranscripts;
    PullRequestToneCache? _pullRequestTones;
    PendingWakeUps? _pendingWakeUps;
    ConsentPromptCoordinator? _promptCoordinator;
    // Disposed with the other UI services below: it holds a constructor-scoped subscription to
    // the shared ticker, which is RefCount'd — an undisposed subscriber keeps the Interval (and
    // this object) running past teardown. Held as a field so it survives StartAsync's own stack
    // frame: the prompt window factory and BuildAndShowMainWindow both close over the SAME
    // instance.
    ActivityViewModel? _activity;
    LaunchApprovalsCoordinator? _launchApprovals;
    WebWorkspaceViewModel? _webWorkspace;
    // Both constructed INSIDE BuildAndShowMainWindow, over the same `service` instance, and read
    // back off the built window's DataContext so they can be disposed.
    HomeViewModel? _home;
    SessionRailViewModel? _rail;
    // Shared by every window Home over this graph, so owned here rather than by any one of them.
    LocalServerRecoveryViewModel? _localServer;
    // Only on a machine whose server is its local installation; a quit settles the upgrade like the install.
    LocalUpgradeController? _localUpgrade;
    LocalSearchController? _localSearch;
    LocalStackViewModel? _localStack;
    // The open Settings window's Background intelligence tab, which the upgrade and a search change wait for.
    BackgroundIntelligenceSettingsViewModel? _intelligenceSettings;
    // The server-side clients that outlive a window rebuild (MainWindowCoordinator can build a
    // second window over the same launch client) and own live transports. Torn down through one
    // holder on both teardown paths, after _home — never before, or a launch still in flight would
    // lose its transport mid-invoke.
    ServerClients? _serverClients;
    // Disposed together, before _serverClients, inside DisposeServerClientsAsync — _directory
    // subscribes to both _remoteAgents and serverLane, so it goes first.
    RemoteAgentsService? _remoteAgents;
    ServerSessionsService? _sessions;
    AgentDirectory? _directory;
    ServerVendorModelCatalog? _modelCatalog;
    GitHubCliReaderProvider? _gh;
    GitHubLinkStatuses? _githubLinks;
    TrayViewModel? _trayVm;
    TrayIconManager? _tray;
    DaemonRestartPendingWatcher? _restartPending;
    ExpectedDaemonRestart? _expectedRestart;
    StaleDaemonNudge? _staleDaemonNudge;
    // Wizard-first mode only: the sign-in driver shutdown cancels and awaits before anything is
    // disposed, and the window that owns dialogs while no main window exists. Both are cleared again
    // by the handoff at the end of RunWizardModeAsync.
    WizardAuthService? _wizardAuth;
    // The History step, kept past the handoff: its import outlives onboarding, so shutdown must still stop it.
    HistoryStepViewModel? _historyImport;
    // Imports of earlier chats started from Settings → Harnesses; shutdown stops every one like setup's.
    readonly List<HistoryImportRun> _settingsImports = [];
    // One per app run, shared by every wizard so a reopened one shows the settled outcome; every
    // close and a quit settle it before moving on.
    LocalInstallController? _localInstall;
    // One fetch per app run, so a reopened wizard never fetches the bundle a second time.
    LocalBundlePrefetch? _localPrefetch;
    Window? _wizardWindow;
    // The onboarding window once its flow has finished, waiting for BuildAndShowMainWindow to take
    // it over so the main surface opens in place rather than in a second window.
    (MainWindow Window, AppState State)? _adoptableWindow;
    // Steady-state re-auth dialog, one at a time, and the graph it runs on. The settle
    // task is FinishSignInAsync for the most recent close; shutdown awaits it so a live attempt is
    // cancelled (or a commit past the boundary finishes) before the process exits — the dialog's
    // counterpart of the wizard sign-in quiesce.
    SignInWindow? _signInWindow;
    ReauthGraph? _signInGraph;
    SettingsWindow? _settingsWindow;
    readonly BehaviorSubject<Action?> _openSearchSettings = new(null);
    readonly BehaviorSubject<Func<bool>?> _openHarnessesSettings = new(null);
    Action? _openAboutSettings;
    FeedbackWindow? _feedbackWindow;
    internal FeedbackWindow? FeedbackWindowForTests => _feedbackWindow;
    readonly AppMenu _appMenu;
    // The menu's uninstall, which a launch from Windows' Installed apps asks this running copy for; null until the
    // app can gather what the confirmation names.
    Action? _requestUninstall;
    // Set when a start fails, and completed once that failure's cleanup has run and its error window is up.
    TaskCompletionSource? _startupFailure;
    // A field, not a local: the report items it retains are enabled only once the profile has
    // resolved, long after the bar is attached.
    AppMenuBar? _menuBar;
    Task? _reauthSettle;
    bool _shutdownStarted;
    bool _shutdownConfirmed;
    bool _setupRestarting;
    bool _uninstalling;
    // 0 = normal shutdown. Set to 1 on a startup failure so the DEFERRED shutdown path (Cmd+Q /
    // platform shutdown while the error window is showing — OnShutdownRequested ->
    // DisposeAndShutdownAsync) still reports failure, instead of TryShutdown()'s platform
    // default of 0 silently overwriting it.
    int _exitCode;

    // Outside a packed bundle Velopack reports not-installed and the coordinator stays inert; a
    // constructor failure degrades the same way rather than taking startup down. In a snap, snapd
    // owns updates and the install is a read-only mount, so Velopack is never consulted.
    static IAppUpdater CreateUpdater(BetaUpdatesSetting betaUpdates, AppUpdateSettings settings) {
        if (SnapLayout.OfRunningBinary() is not null) return InertAppUpdater.Instance;

        try {
            return new VelopackAppUpdater(settings.Read().EffectiveFeed, () => betaUpdates.Choice);
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app: updater unavailable: {ex.Message}");
            return InertAppUpdater.Instance;
        }
    }

    public override void Initialize() {
        AvaloniaXamlLoader.Load(this);
        // The themed brushes are declared without colors. A fixed Light start keeps the headless tests
        // independent of the machine's theme; the app paints the saved or system scheme before its first window.
        if (!new DesktopPalette(this).TryApply(DesktopTheme.Light))
            throw new InvalidOperationException("The Light theme in Design/Themes.axaml is missing a palette entry.");
        ScrollReveal.Register();
        ProgressiveDisclosureViewModel.Shared.Restore(_progressiveDisclosure, _appState);
        LineSelection.Install();
        ToolTipFocusGate.Install();
        InputModality.Install();
        FullOpacityPlaceholder.Install();
        PlatformTextRendering.Install(Program.Host.TextRendering);
        ReducedMotion.Install();
        CaretBlink.Install();
        // Here, not later: Avalonia exports the app menu right after Initialize, substituting its own
        // "About Avalonia" when there is none.
        NativeMenu.SetMenu(this, _appMenu.Menu);
    }

    public override void OnFrameworkInitializationCompleted() {
        ClientAgent.Process = ClientAgent.Desktop;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
            // Closing the main window hides it; only an explicit quit ends the process.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += OnShutdownRequested;
            var windowLifecycle = new DesktopWindowLifecycle(this.TryGetFeature<IActivatableLifetime>(),
                () => _shutdownStarted ? null : MainWindowAction(_coordinator, AppOpenEntry.Dock), AppKitDock.SetVisible);
            _windowLifecycle = windowLifecycle;
            desktop.Exit += (_, _) => { windowLifecycle.Dispose(); Program.Host.Dispose(); };
            // The install, update and uninstall paths below can open dialogs: they open in the user's scheme.
            ConfigureDesktopAppearance();
            Program.Host.SingleInstance.UninstallRequested += () => Dispatcher.UIThread.Post(() => {
                // A copy started to uninstall is already asking or removing; a second question would start a second removal.
                if (_shutdownStarted || _uninstalling || _uninstallRun is not null || _uninstallMode is not null) return;
                if (_requestUninstall is { } request) {
                    MainWindowAction(_coordinator, AppOpenEntry.Other)?.Invoke();
                    request();
                } else {
                    _ = UninstallBeforeMainAppAsync(desktop);
                }
            });
            Program.Host.SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(() => {
                if (_uninstallRun is not null && desktop.MainWindow is { } uninstallWindow) {
                    if (uninstallWindow.WindowState == WindowState.Minimized) uninstallWindow.WindowState = WindowState.Normal;
                    uninstallWindow.Activate();
                    return;
                }
                if (_shutdownStarted) return;
                if (MainWindowAction(_coordinator, AppOpenEntry.SecondLaunch) is { } showMain) {
                    showMain();
                    return;
                }
                // Onboarding and the startup screens come before the main window exists.
                var startup = _wizardWindow is { IsVisible: true } wizard ? wizard : desktop.Windows.FirstOrDefault(w => w.IsVisible);
                if (startup is null) return;
                if (startup.WindowState == WindowState.Minimized) startup.WindowState = WindowState.Normal;
                startup.Activate();
            });
            if (_uninstallMode is not null) {
                RunUninstallMode(desktop, _uninstallMode);
            } else {
                ReceiveAppLinks(desktop);
                // Install the menu before startup can show a window.
                _menuBar = new AppMenuBar(new ShellUrlOpener(), () => desktop.Windows, () => MainWindowAction(_coordinator, AppOpenEntry.Menu));
                _menuBar.Install();
                _ = StartAsync(desktop);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    void ReceiveAppLinks(IClassicDesktopStyleApplicationLifetime desktop) {
        if (AppLink.FirstIn(desktop.Args ?? []) is { } launchLink) _appLinks.Raise(launchLink);
        Program.Host.SingleInstance.LinkRequested += _appLinks.Raise;
        // macOS hands a link to the running copy, or to the copy it starts for one, as an activation.
        if (this.TryGetFeature<IActivatableLifetime>() is { } activation)
            activation.Activated += (_, e) => {
                if (e is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } link) _appLinks.Raise(link.Uri.OriginalString);
            };
    }

    // Setup can take as long as the user likes, and has no profile to open an item in until it is done.
    void SendAppLinksToTheWebDuringSetup() {
        var web = new AppLinkRouter(new ShellUrlOpener(), () => null, _ => false, _ => false, _ => false);
        _appLinksDuringSetup = link => Dispatcher.UIThread.Post(() => web.Open(link));
        _appLinks.Listen(_appLinksDuringSetup);
    }

    // Opens a link once the main window is up, after any update hand-over, so it lands on the window the user sees.
    async Task OpenAppLinksAsync(AppLinkRouter router) {
        await _updateHandedOver.Task;
        Dispatcher.UIThread.Post(() => {
            _appLinks.Ignore(_appLinksDuringSetup);
            _appLinks.Listen(link => Dispatcher.UIThread.Post(() => {
                if (!_shutdownStarted) router.Open(link);
            }));
        });
    }

    // A failed startup latches the coordinator but keeps it, and a quit latches it too: showing a
    // window from either would run the window factory over a graph that is being torn down.
    internal static Action? MainWindowAction(MainWindowCoordinator? coordinator, AppOpenEntry entry) =>
        coordinator is { QuitInProgress: false } c ? () => c.ShowMainWindow(entry) : null;

    // This continuation is the ONLY path to a visible window: OnFrameworkInitializationCompleted
    // fires it fire-and-forget and returns immediately, so an exception escaping here would
    // otherwise leave a live process with an empty dispatcher loop, no window, and no error
    // surface (stderr is invisible for a GUI-launched WinExe) — it must fail loudly instead.
    /// <param name="guarded">False when the install guard already ran and let this launch go on.</param>
    async Task StartAsync(IClassicDesktopStyleApplicationLifetime desktop, bool guarded = true) {
        try {
            if (guarded) {
                _startedAt = _time.GetUtcNow();
                StartupMarks.Mark("app_started", ("executable", Environment.ProcessPath),
                    ("update_relaunch", Program.Host.UpdateRelaunch ? "true" : null),
                    ("installed_handoff", desktop.Args?.Contains("--kcap-installed", StringComparer.Ordinal) == true ? "true" : null));
                if (RunInstallLocationGuard(desktop)) return; // the guard window owns the rest of this run
                if (await RunLegacyInstallGuardAsync(desktop)) return;
            }
            _updater = CreateUpdater(_betaUpdates, UpdateSettings);
            if (UpdateCoordinator.TryApplyPendingAtStartup(_updater, Program.Host.UpdateRelaunch,
                    HandOver(AppUpdateTransition.PendingAtStartup), LifecycleLog)) return; // the process is being replaced
            TakeUpdateTransition();

            // The lane is constructed first — every daemon mutation routes through this one instance, and its dependencies need neither a resolved profile nor a live service.
            var laneRunner = new ProcessRunner(_time);
            var laneProbe  = NewTerminalProbe(laneRunner);
            var channel    = new OutcomeChannel();
            var lane = new DaemonMutationLane(
                _daemonStore, laneProbe, channel, ResolvePinnedCli,
                (request, pinnedPath) => new KcapCli(
                    laneRunner, pinnedPath, request.DaemonName, request.Profile, laneProbe.TerminalPathAsync,
                    canonicalServer: request.CanonicalServer),
                _ => new OneShotObservation(_daemonStore, _time, OneShotProbeTimeout),
                _time);
            _lane = lane;
            _adoption = BuildCliAdoption(lane, laneRunner, laneProbe);

            // Before setup can open: an uninstall asked for from Installed apps while it is up should still ask, and a
            // link clicked while it is up should reach it.
            if (OperatingSystem.IsWindows()
             && Platform.Windows.VelopackInstall.Current(Environment.ProcessPath, Program.Host.CliDirectory) is { } installed)
                RegisterThisInstall(installed);

            var gateStarted = _time.GetTimestamp();
            var (gate, profiles) = await ResolveAndEvaluateGateAsync(_config, _foreignHttp.GetRequiredService<TokenStore>(), _serverEnv, _localRoot, _time, _shutdown.Token);
            var gateTook = _time.GetElapsedTime(gateStarted);
            var showWizard = ShouldShowWizard(gate, desktop.Args);
            if (showWizard) SendAppLinksToTheWebDuringSetup();
            TimeSpan? graphTook = null;
            await RunWizardThenBuildGraphAsync(
                gate, profiles, showWizard,
                (current, currentProfiles) => RunWizardModeAsync(desktop, lane, channel, laneRunner, laneProbe, currentProfiles,
                    alreadyAuthenticated: current is GateResult.Complete),
                () => ResolveAndEvaluateGateAsync(_config, _foreignHttp.GetRequiredService<TokenStore>(), _serverEnv, _localRoot, _time, _shutdown.Token),
                (current, currentProfiles, laneQuiesced) => {
                    var graphStarted = _time.GetTimestamp();
                    BuildDaemonGraph(desktop, lane, channel, laneProbe, current, currentProfiles, laneQuiesced);
                    graphTook = _time.GetElapsedTime(graphStarted);
                },
                () => LocalSetupState.Pending(_localRoot), _shutdown.Token, () => LocalSetupCannotRetry(_localInstall));
            if (graphTook is { } graphAndWindow) {
                var window = _windowBuild ?? TimeSpan.Zero;
                var windowBuilt = _windowBuild is not null;
                var at = StartupMarks.Now;
                _ = Task.Run(() => StartupMarks.Mark("startup_phases", at, ("gate_ms", StartupMarks.Milliseconds(gateTook)),
                    ("graph_ms", StartupMarks.Milliseconds(graphAndWindow - window)),
                    ("window_ms", windowBuilt ? StartupMarks.Milliseconds(window) : null),
                    ("wizard", showWizard ? "true" : null)));
            }

            // After the wizard, so a service it installs is already the app's; off the UI thread.
            _adoption?.Start(_wizardPathLink);
            // Integration repair must not delay the main window or prevent access to the app.
            if (OperatingSystem.IsMacOS() && !_shutdown.IsCancellationRequested) {
                // Let Loaded attach the notification overlay before an immediate repair failure.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var notice = await new ApplicationIntegrationRefresh(_config, new ProcessRunner(_time))
                    .RunPendingAsync(InstallLocation.BundleRoot(Environment.ProcessPath), _shutdown.Token);
                if (notice is not null) _coordinator?.Window?.Notifier?.Notify(notice);
                _ = RetirePreviousBundleAsync(InstallLocation.BundleRoot(Environment.ProcessPath));
            }
            if (OperatingSystem.IsWindows() && !_shutdown.IsCancellationRequested
             && Platform.Windows.VelopackInstall.Current(Environment.ProcessPath, Program.Host.CliDirectory) is { } install) {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var notice = await RefreshIntegrationsAfterUpdateAsync(install);
                if (notice is not null) _coordinator?.Window?.Notifier?.Notify(notice);
            }
            if (_legacyRetirement is { } retirement && !_shutdown.IsCancellationRequested)
                _coordinator?.Window?.Notifier?.Notify(retirement.Message);
            if (_updateNotApplied is { } failed && !_shutdown.IsCancellationRequested)
                _coordinator?.Window?.Notifier?.Notify(
                    $"kcap {failed.To} did not install. This is still kcap {CapacitorVersion.CurrentDisplay()}, and the update is offered again shortly.");
        } catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) {
            // A quit landing mid-startup (gate evaluation, the wizard's PATH probe, the post-wizard
            // re-resolve) is not a startup failure: the shutdown path already owns teardown, and an
            // error window here would both lie and outlive the quit.
            _wizardWindow = null;
            _wizardAuth = null;
        } catch (Exception ex) {
            // A quit during cleanup must retain the startup failure's exit code.
            _exitCode = 1;
            _shutdown.Cancel();
            // The app this would tear down is going away here; an uninstall asked for from now on is asked over the error window.
            _requestUninstall = null;
            var failure = _startupFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var settled = Disposable.Create(() => failure.TrySetResult());
            // Block window recreation and hide-on-close before cleanup can yield.
            _coordinator?.QuitInProgress = true;
            LatchNavigation();
            if (_wizardWindow is { IsVisible: true } wizard) wizard.Close();
            if (TakeAdoptableWindow() is { } adoptable) adoptable.Window.Close();
            Console.Error.WriteLine($"kcap app failed to start: {ex}");
            Program.RecordStartupFailure(ex);
            await QuiesceAppAsync(_wizardAuth, _historyImport, _localInstall,
                lifecycle: null, lane: null, QuiesceShutdownCap, _time);
            await _workspaceTeardown.DrainAsync();
            await HandleStartupFailureAsync(
                desktop, ex, _service, _shutdown,
                [_tray, _trayVm, _promptCoordinator, _consent, _desktopNotifications, _notificationSink,
                    _notificationSessions, _notificationSettings, _permissionFeed, _attention, _handoffDrafts, _commands, _permissions, _accounts, _sessionAccess, _remoteTranscripts,
                    _pullRequestTones, _pendingWakeUps, _launchApprovals, _webWorkspace, _activity, _home, _localServer, _localStack, _rail, _pause, _staleDaemonNudge, _restartPending, _expectedRestart,
                    _adoption],
                _lifecycle, _lane, _localUpgrade, _localSearch, _menuBar, _coordinator);
            await DisposeServerClientsAsync(); // after _home above
            // all already disposed above — never let a later OnShutdownRequested (e.g. Cmd+Q
            // while the error window is up) dispose any of them a second time
            _service = null;
            _lifecycle = null;
            _lane = null;
            _localUpgrade = null;
            _localSearch = null;
            _shimOffer = null; // no disposal of its own (see field comment) — just drop the reference
            _adoption = null;
            _consentFlip = null; // same — no disposal of its own
            _tray = null;
            _trayVm = null;
            _promptCoordinator = null;
            _consent = null;
            _desktopNotifications = null;
            _notificationSink = null;
            _notificationSessions = null;
            _notificationSettings = null;
            _permissionFeed = null;
            _attention = null;
            _handoffDrafts = null;
            _commands = null;
            _permissions = null;
            _accounts = null;
            _usageClock = null;
            _sessionAccess = null;
            _remoteTranscripts = null;
            _pullRequestTones = null;
            _pendingWakeUps = null;
            _pause = null;
            _activity = null;
            _launchApprovals = null;
            _webWorkspace = null;
            _home = null;
            _localServer = null;
            _rail = null;
            _wizardAuth = null;
            _historyImport = null;
            _localInstall = null;
            _wizardWindow = null;
        }
    }

    Action<UpdateCandidate> HandOver(string entry) => candidate =>
        AppUpdateTransition.Begin(entry, _updater.InstalledVersion, candidate.Version, _time, _updates?.DaemonLeftStopped == true).Save(_config);

    /// The agents' hooks, MCP servers and skills were installed by the kcap this update replaced, so a launch that
    /// finishes an update has the new bundled CLI install them again. The marker outlives a failed run, which the
    /// next launch retries. Scheduled whatever the sign-in state: an expired token still has integrations to
    /// refresh, and every refresh step is a no-op for an agent kcap was never installed into.
    async Task<string?> RefreshIntegrationsAfterUpdateAsync(Platform.Windows.VelopackInstall install) {
        var refresh = new ApplicationIntegrationRefresh(_config, new ProcessRunner(_time));
        if (_postUpdate is not null) {
            try {
                await Task.Run(() => refresh.Schedule(install.Root), _shutdown.Token);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                // Lock timeout, mutex ACL or a marker AV holds open: none of them may fail the launch.
                Console.Error.WriteLine($"kcap: could not schedule the integration refresh: {ex.Message}");
            }
        }
        return await refresh.RunPendingAsync(install.Root, install.Cli, _shutdown.Token);
    }

    /// Reads what an update left for this launch. A record for another version is an update that did not apply:
    /// Velopack relaunches the old version after a failed apply, so it is reported rather than finished.
    void TakeUpdateTransition() {
        var running = _updater.InstalledVersion ?? CapacitorVersion.CurrentDisplay();
        var transition = AppUpdateTransition.Take(_config, _time);
        if (transition is null && Program.Host.UpdateRelaunch)
            transition = new AppUpdateTransition("relaunch", AppUpdateTransition.InApp, null, running, _startedAt);
        if (transition is null) return;
        var fields = new[] {
            ("operation", transition.Id), ("entry", transition.Entry), ("from", transition.From), ("to", transition.To),
            ("handover_ms", ((long)(_startedAt - transition.StartedAt).TotalMilliseconds).ToString(CultureInfo.InvariantCulture)),
        };
        if (transition.AppliedTo(running)) {
            _postUpdate = transition;
            LifecycleLog.Write("update_relaunched", fields);
        } else {
            _updateNotApplied = transition;
            LifecycleLog.Write("update_not_applied", [.. fields, ("running", running)]);
        }
    }

    /// A launch that owes its local server an upgrade finishes an update whatever route installed it. The disk image
    /// and a copy dragged over the old app leave no record, and the upgrade would otherwise stop and start the server
    /// under the main window.
    AppUpdateTransition? InferUpdate(bool localUpgradeOwed) {
        if (!localUpgradeOwed) return null;
        var running = CapacitorVersion.CurrentDisplay();
        if (LocalEndpoints.Read(_localRoot).Active?.Version is not { } local || !PrereleaseSemver.IsNewer(running, local)) return null;
        LifecycleLog.Write("update_inferred", ("local_server", local), ("to", running));
        return new AppUpdateTransition("components", AppUpdateTransition.Installer, null, running, _startedAt);
    }

    AppUpdateTransition? _updateNotApplied;
    Platform.Windows.LegacyRetirementOutcome? _legacyRetirement;
    Action? _closeUpdateFinishWindow;
    // Completes once no update is being finished: at once on an ordinary launch, else when its steps settle.
    // The command-line tool offer waits for it, since its prompt would otherwise land in the middle of the update.
    readonly TaskCompletionSource _updateHandedOver = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool _holdingMainWindow;

    void ShowUpdateCheckProgress(UpdateCheckProgress? progress) {
        _updateCheckProgress = progress;
        if (progress is null) {
            _updateCheckWindow?.Close();
            _updateCheckHidden = false;
        } else if (!_shutdownStarted && !_updateCheckHidden) {
            if (_updateCheckWindow is null) {
                var window = new UpdateCheckWindow { DataContext = progress };
                window.Closed += (_, _) => {
                    _updateCheckWindow = null;
                    _updateCheckHidden = true;
                };
                _updateCheckWindow = window;
                window.Show();
                window.Activate();
            } else {
                _updateCheckWindow.DataContext = progress;
            }
        }
    }

    Task CheckForAppUpdatesAsync() {
        _updateCheckHidden = false;
        ShowUpdateCheckProgress(_updateCheckProgress);
        return _updates?.CheckForUpdatesAsync() ?? Task.CompletedTask;
    }

    Task RunUpdateMenuActionAsync() {
        _updateCheckHidden = false;
        ShowUpdateCheckProgress(_updateCheckProgress);
        return _updates?.RunMenuActionAsync() ?? Task.CompletedTask;
    }

    void ShowUpdateFinishWindow(AppUpdateTransition transition, IObservable<AttachStatus> status,
            IObservable<(string? Version, string? Connection)> daemon, IObservable<DaemonRestartWait> restartPending, IObservable<LocalStepInput?> local,
            IObservable<DaemonOnOtherInstall?> otherInstall) {
        var vm = new UpdateFinishViewModel(transition, status, daemon, restartPending, local, _time, otherInstall);
        var window = new UpdateFinishWindow { DataContext = vm };
        _home?.AttachUpdateProgress(vm.Progress);
        var opened = false;
        void BringForward() {
            if (opened) return;
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Show();
            window.Activate();
        }
        void Open() {
            if (opened) return;
            opened = true;
            _closeUpdateFinishWindow = null;
            _holdingMainWindow = false;
            if (_coordinator is { } coordinator) coordinator.ShowInstead = null;
            LifecycleLog.Write("update_finished", ("operation", transition.Id), ("settled", vm.IsSettled ? "true" : "false"),
                ("steps", string.Join("; ", vm.Steps.Select(row => $"{row.Step.Title}: {row.Step.State}"))),
                ("seconds", (_time.GetUtcNow() - _startedAt).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)));
            if (!_shutdownStarted) _coordinator?.ShowMainWindow(AppOpenEntry.UpdateFinished);
            window.Close();
            // Opened early, it keeps following the steps for the launcher until they settle.
            if (vm.IsSettled) Settled();
            else vm.Progress.Where(p => !p.Finishing).Take(1).Subscribe(_ => Dispatcher.UIThread.Post(Settled));
        }
        void Settled() {
            vm.Dispose();
            _updateHandedOver.TrySetResult();
        }
        var earlierInstances = OperatingSystem.IsMacOS() ? QuitEarlierInstancesAsync(BringForward) : Task.CompletedTask;
        vm.Completed += () => _ = CompleteUpdateAsync(earlierInstances, () => Dispatcher.UIThread.Post(Open));
        vm.OpenRequested += Open;
        window.Closed += (_, _) => Open();
        _closeUpdateFinishWindow = Open;
        if (_coordinator is { } holder) holder.ShowInstead = BringForward;
        BringForward();
    }

    /// Automatic handover waits for predecessor shutdown; an explicit early handover calls Open directly.
    internal static async Task CompleteUpdateAsync(Task earlierInstances, Action open) {
        await earlierInstances.ConfigureAwait(false);
        open();
    }

    async Task QuitEarlierInstancesAsync(Action afterwards) {
        try {
            using var self = Process.GetCurrentProcess();
            var startedAt = self.StartTime;
            var (count, exited) = await Task.Run(() => InstalledAppProcesses.QuitEarlierAsync(startedAt, _time, _shutdown.Token));
            if (count == 0) return;
            LifecycleLog.Write("earlier_instances_quit", ("count", count.ToString(CultureInfo.InvariantCulture)), ("exited", exited ? "true" : "false"));
            Dispatcher.UIThread.Post(afterwards);
        } catch (OperationCanceledException) { }
    }

    /// From the moment an update is accepted until this process exits, which quiescing can stretch.
    void ShowUpdateClosingWindow() {
        if (_updates?.ReadyVersion is not { } to) return;
        var window = new UpdateFinishWindow { DataContext = UpdateFinishViewModel.Closing(to, _time, _updates?.DaemonHandoff ?? DaemonHandoff.None) };
        foreach (var other in (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.ToArray() ?? []) other.Hide();
        window.Show();
        window.Activate();
    }

    /// Where the installer stops the daemon and it leaves no restart marker (Windows), an outage just after an update
    /// relaunch is the expected one. Elsewhere the marker is the evidence, and a daemon that was already down is not.
    bool AppJustUpdated() =>
        OperatingSystem.IsWindows() && _postUpdate is not null && _time.GetUtcNow() - _startedAt < TimeSpan.FromMinutes(2);

    /// The first launch of a version upgrades its committed local server, whichever route installed it. The
    /// stamp moves once that settles without failing, so a failure is tried again on the next launch and an
    /// ordinary launch does nothing.
    async Task SettleComponentsAsync(LocalUpgradeController? localUpgrade, bool isLocalServer, Action skipped) {
        var version = CapacitorVersion.CurrentDisplay();
        try {
            if (!AppComponentStamp.Owed(_config, version)) return;
            if (localUpgrade is null || !isLocalServer) {
                // Settled only with no local installation at all: one the app does not resolve to right now, signed
                // out or on another profile, still owes its upgrade to the launch that does.
                if (LocalEndpoints.Read(_localRoot).Active is not null) return;
                AppComponentStamp.Write(_config, version);
                LifecycleLog.Write("components_settled", ("version", version), ("local_upgrade", "no_local_installation"));
                return;
            }
            void OnSettled(LocalUpgradeOutcome outcome) {
                localUpgrade.Settled -= OnSettled;
                var (result, detail) = outcome switch {
                    LocalUpgradeOutcome.Upgraded u => ("upgraded", $"{u.From} -> {u.To}"),
                    LocalUpgradeOutcome.NothingToDo n => ("nothing_to_do", n.Reason),
                    LocalUpgradeOutcome.NotPublished p => ("not_published", p.Message),
                    LocalUpgradeOutcome.Failed f => ("failed", $"{f.Code}: {f.Message} (switched: {f.Switched})"),
                    _ => ("unknown", null),
                };
                LifecycleLog.Write("local_upgrade_settled", ("version", version), ("result", result), ("detail", detail));
                if (!AppComponentStamp.SettledBy(outcome)) return;
                try { AppComponentStamp.Write(_config, version); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    Console.Error.WriteLine($"kcap: could not record the settled components: {ex.Message}");
                }
            }
            localUpgrade.Settled += OnSettled;
            var started = await localUpgrade.StartAfterUpdateAsync(true, true, () => LocalSetupState.Pending(_localRoot), _shutdown.Token);
            if (!started) {
                localUpgrade.Settled -= OnSettled;
                skipped();
            }
            LifecycleLog.Write(started ? "local_upgrade_started" : "local_upgrade_skipped", ("version", version),
                ("reason", started ? null : "setup_pending"));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: could not settle the local components: {ex.Message}");
        }
    }

    // A standalone launch and the app menu share the same window and removal pipeline.
    // The menu supplies preparation so normal app services stop before cleanup starts.
    void RunUninstallMode(IClassicDesktopStyleApplicationLifetime desktop, UninstallMode uninstall) {
        if (uninstall.Confirm) _ = ConfirmThenUninstallAsync(desktop);
        else StartUninstall(desktop, uninstall, prepareApp: false);
    }

    // Best effort: an entry left as the installer wrote it still uninstalls, only without the question, and without the
    // link registration a kcap:// link opens nothing.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void RegisterThisInstall(Platform.Windows.VelopackInstall install) {
        if (Environment.ProcessPath is not { } exe) return;
        try {
            Platform.Windows.WindowsUninstallCommand.PointAtApp(install.Root, exe);
        } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) {
            Console.Error.WriteLine($"kcap: could not point Installed apps at kcap's own uninstall: {ex.Message}");
        }
        try {
            Platform.Windows.WindowsLinkScheme.Register(exe);
        } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) {
            Console.Error.WriteLine($"kcap: could not register kcap:// links: {ex.Message}");
        }
    }

    async Task ConfirmThenUninstallAsync(IClassicDesktopStyleApplicationLifetime desktop) {
        try {
            if (Platform.Windows.VelopackInstall.Current(Environment.ProcessPath, Program.Host.CliDirectory) is not { } install) {
                await Console.Error.WriteLineAsync("kcap: uninstalling from the app needs kcap installed by its Windows installer.");
                desktop.Shutdown(1);
                return;
            }
            var facts = UninstallFactsWithoutApp(install.Root);
            var request = UninstallConfirmation.Build(await facts.GatherAsync(_shutdown.Token));
            var (accepted, removeSettings) = await ShowLifecycleChoiceDialogAsync(null, request.Prompt, _shutdown.Token);
            if (!accepted) {
                desktop.Shutdown(0);
                return;
            }
            StartUninstall(desktop, request.Mode(removeSettings), prepareApp: false);
        } catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) {
        } catch (Exception ex) {
            await Console.Error.WriteLineAsync($"kcap: could not start the uninstall: {ex.Message}");
            desktop.Shutdown(1);
        }
    }

    bool StartUninstall(IClassicDesktopStyleApplicationLifetime desktop, UninstallMode uninstall, bool prepareApp) {
        var previous = prepareApp ? desktop.Windows.ToArray() : [];
        var runner = new ProcessRunner(_time);
        var probe = NewTerminalProbe(runner);
        var cli = NewWizardCli(_config, _serverEnv, _localRoot, runner, ResolvePinnedCli().Path, probe);
        var quitting = false;
        void Quit(int exitCode) {
            if (quitting) return;
            quitting = true;
            desktop.Shutdown(exitCode);
        }
        Func<Task>? prepare = prepareApp ? () => PrepareAppForUninstallAsync(previous) : null;
        bool HasSettings() => File.Exists(AppConfig.GetConfigPath(_config));
        var run = OperatingSystem.IsMacOS()
            ? uninstall.BuildRun(Environment.ProcessPath, root => new MacAppRemoval(runner, _userHome, _config, root), cli, () => Quit(0), prepare: prepare,
                hasSettings: HasSettings)
            : OperatingSystem.IsLinux()
                ? uninstall.BuildAppImageRun(AppImageInstall.Detect(Environment.GetEnvironmentVariable),
                    install => new LinuxAppRemoval(runner, _userHome, _config, install, Environment.GetEnvironmentVariable, _time), cli, () => Quit(0), prepare: prepare,
                    hasSettings: HasSettings)
                : OperatingSystem.IsWindows()
                    ? BuildWindowsUninstallRun(desktop, uninstall, cli, () => Quit(0), prepare, HasSettings)
                    : null;
        if (run is null) {
            Console.Error.WriteLine(OperatingSystem.IsWindows()
                ? "kcap: uninstalling from the app needs kcap installed by its Windows installer."
                : "kcap: uninstalling from the app needs the installed kcap.app or the kcap AppImage.");
            if (!prepareApp) Dispatcher.UIThread.Post(() => Quit(1));
            return false;
        }

        var window = UninstallWindow.ShowProgress(previous, run);
        _uninstallRun = run;
        window.Closed += (_, _) => Quit(0);
        desktop.MainWindow = window;
        _ = run.RunAsync();
        return true;
    }

    // Update.exe ends every process running from the install, this one included, so the removal hands
    // the install to it only from the exit, after the user has read the result.
    static UninstallRunViewModel? BuildWindowsUninstallRun(IClassicDesktopStyleApplicationLifetime desktop, UninstallMode uninstall,
            IKcapCli cli, Action quit, Func<Task>? prepare, Func<bool> hasSettings) {
        if (!OperatingSystem.IsWindows()) return null;
        if (Platform.Windows.VelopackInstall.Current(Environment.ProcessPath, Program.Host.CliDirectory) is not { } install) return null;
        var removal = new Platform.Windows.WindowsAppRemoval(install,
            new WindowsUserPathInstaller(new WindowsUserPathStore(), new WindowsPathProbe()));
        var run = uninstall.BuildVelopackRun(install, _ => removal, cli, quit, prepare: prepare, hasSettings: hasSettings);
        if (run is not null) desktop.Exit += (_, _) => removal.StartUninstallerIfSet();
        return run;
    }

    async Task PrepareAppForUninstallAsync(IReadOnlyList<Window> previous) {
        _shutdownStarted = true;
        _coordinator?.QuitInProgress = true;
        LatchNavigation();
        _appMenu.SetSettingsAction(null);
        _appMenu.SetCheckForUpdatesAction(null);
        _appMenu.SetSetupAction(null);
        _appMenu.SetUninstallAction(null);
        _requestUninstall = null;
        _shutdown.Cancel();
        await DisposeAppAsync(shutdown: false);
        // Close normal windows while their persisted state still exists. Their shutdown latch
        // makes late close notifications inert after the shared services have been disposed.
        foreach (var window in previous) window.Close();
        if (_serverHttp is { } serverHttp) { _serverHttp = null; await serverHttp.DisposeAsync(); }
        await _foreignHttp.DisposeAsync();
        // No crash handler may recreate the config directory after the CLI removes it.
        Program.StopCrashLoggingForUninstall();
    }

    // macOS only: elsewhere there is no bundle. Returns true when a window was shown and startup
    // must stop here; the window's buttons end the process.
    bool RunInstallLocationGuard(IClassicDesktopStyleApplicationLifetime desktop) {
        if (!OperatingSystem.IsMacOS()) return false;
        var root = InstallLocation.BundleRoot(Environment.ProcessPath);
        var kind = InstallLocation.Classify(root, _userHome.Path);
        if (kind == InstallLocationKind.NotABundle) return false;
        if (InstallLocation.Passes(kind) && Path.GetFileName(root!) == "kcap.app"
                && desktop.Args?.Contains("--kcap-installed", StringComparer.Ordinal) == true) return false;
        var userApps = Path.Combine(_userHome.Path, "Applications");
        var directories = ApplicationsMover.ApplicationDirectories(root!, userApps);
        var runner = new ProcessRunner(_time);
        var launcher = new ApplicationsLauncher(runner, InstalledAppState, _time, installationHandoff: true);
        ApplicationsInstallPlan plan = null!;
        string? replacedVersion = null;
        InstallLocationWindow? shown = null;
        ApplicationsMover Mover(string apps) => new(runner, ApplicationsMover.PromoteExclusive, apps,
            swap: ApplicationsMover.SwapAtomic, isRunning: InstalledAppRunning,
            quitRunning: QuitInstalledAppAsync,
            migrateReferences: () => new ApplicationReferences(runner, _userHome, _daemonStore, _time, _config),
            activate: async (target, ct) => {
                new ApplicationIntegrationRefresh(_config, runner).Schedule(target);
                RecordInstallerHandover(plan, replacedVersion);
                return await launcher.OpenAsync(target, ct);
            }, userApplicationsDir: userApps, retirement: new ApplicationRetirement(_config, _time), systemApplicationsDir: "/Applications");
        var mover = Mover(directories[0]);
        plan = mover.Inspect(root!);
        if (directories.Count == 1 && !ShouldPromptToInstall(kind, root!, plan)) return false;
        // Shutdown(0) closes this window as a side effect, which the window's own Closed handler
        // below turns back into a Quit call — this flag is what keeps that reentry from calling
        // Shutdown twice, whichever of the three paths (Quit, a successful move, or the titlebar
        // close) got there first.
        var quitting = false;
        void Quit() {
            if (quitting) return;
            quitting = true;
            desktop.Shutdown();
        }
        // Running as the installed copy, only a leftover older bundle prompted: declining goes on with this launch,
        // so a bundle that cannot be removed never locks the user out of the app.
        var installed = InstallLocation.Passes(kind) && Path.GetFileName(root!) == KcapBundle.BundleName
            && directories.Contains(Path.GetDirectoryName(Path.GetFullPath(root!)));
        void NotNow() {
            if (quitting) return;
            quitting = true;
            LifecycleLog.Write("install_deferred", ("replaces", string.Join(", ", plan.Replaces)));
            if (ReferenceEquals(desktop.MainWindow, shown)) desktop.MainWindow = null;
            shown?.Close();
            // The guard waits on the user as long as setup does, so the window after it reads the state afresh.
            _startupState = null;
            _ = StartAsync(desktop, guarded: false);
        }
        var window = BuildInstallLocationWindow(
            kind,
            move: async () => {
                replacedVersion = ReplacedVersion(plan);
                LifecycleLog.Write("install_started", ("action", plan.Action.ToString()), ("source", root), ("target", plan.Target),
                    ("from", plan.InstalledVersion), ("to", plan.SourceVersion), ("replaces", string.Join(", ", plan.Replaces)),
                    ("update_relaunch", Program.Host.UpdateRelaunch ? "true" : null));
                var outcome = await mover.MoveAsync(root!, _shutdown.Token);
                LifecycleLog.Write(outcome.Moved ? "install_completed" : "install_failed", ("target", outcome.InstalledPath),
                    ("error", outcome.Error), ("permission_denied", outcome.PermissionDenied ? "true" : null));
                if (outcome.Moved) {
                    if (plan.Action == ApplicationsInstallAction.OpenInstalled
                            && !await launcher.OpenAsync(outcome.InstalledPath!, _shutdown.Token))
                        return new MoveOutcome(false, outcome.InstalledPath, "Could not confirm kcap opened. Open the installed copy, then quit this window.");
                    Quit();
                }
                return outcome;
            },
            quit: installed ? NotNow : Quit, plan: plan,
            destinations: directories.Count > 1 ? directories : null,
            userApplicationsDirectory: userApps, quitLabel: installed ? "Not now" : null,
            keepable: directories.Count > 1 && ApplicationsMover.InstalledInEach(directories)
                ? directories.Where(directory => Mover(directory).Inspect(root!).RetiresOthersIn(directories)).ToArray()
                : null,
            selectDestination: directory => {
                mover = Mover(directory);
                plan = mover.Inspect(root!);
                return plan;
            });
        shown = window;
        desktop.MainWindow = window;
        window.Show();
        // The user already chose to update; a relaunch that lands here only has the move left to finish it.
        if (Program.Host.UpdateRelaunch && directories.Count == 1 && plan.Action != ApplicationsInstallAction.Blocked)
            Dispatcher.UIThread.Post(window.StartMove);
        return true;
    }

    /// Windows only: true when this copy handed its launch to the kcap install and is shutting down.
    async Task<bool> RunLegacyInstallGuardAsync(IClassicDesktopStyleApplicationLifetime desktop) {
        if (!OperatingSystem.IsWindows()) return false;
        var (handedOver, retirement) = await Platform.Windows.WindowsLegacyInstallGuard.RunAsync(
            Program.Host.CliDirectory, _config, [_config.Directory, _daemonStore.Directory, _localRoot.Directory],
            new ProcessRunner(_time), LifecycleLog.Write, _shutdown.Token);
        if (handedOver) {
            desktop.Shutdown();
            return true;
        }
        _legacyRetirement = retirement;
        return false;
    }

    async Task AdoptAppWideExperimentsAsync(string profile) {
        try {
            var store = new ExperimentalSettingsStore(_config);
            if (!await store.AdoptAppWideAsync(profile, _shutdown.Token))
                Console.Error.WriteLine($"kcap: {store.Path} could not be read; experimental switches stay per profile until it is fixed");
        } catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not move the desktop experimental switches to the app: {ex.Message}");
        }
    }

    async Task RetirePreviousBundleAsync(string? bundleRoot) {
        try {
            await Task.Run(() => new ApplicationRetirement(_config, _time).RunPendingAsync(bundleRoot, _shutdown.Token));
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            Console.Error.WriteLine($"kcap: could not remove the previous app bundle: {ex.Message}");
        } catch (OperationCanceledException) { }
    }

    /// An installed copy still prompts while an older bundle it supersedes remains: the daemon's service and the
    /// terminal link may point into that bundle, and it can be opened beside this one.
    internal static bool ShouldPromptToInstall(InstallLocationKind kind, string root, ApplicationsInstallPlan plan) =>
        !InstallLocation.Passes(kind) || Path.GetFullPath(root) != Path.GetFullPath(plan.Target) || plan.Replaces.Count > 0;

    /// The installed copy finishes an update when it replaces an older version, or when this copy is itself the
    /// relaunch of one, already updated in place under another name; a first install has nothing to finish.
    void RecordInstallerHandover(ApplicationsInstallPlan plan, string? previous) {
        if (plan.SourceVersion is not { } to) return;
        var from = previous is not null && PrereleaseSemver.IsNewer(to, previous) ? previous : null;
        if (from is null && !Program.Host.UpdateRelaunch) return;
        try {
            AppUpdateTransition.Begin(AppUpdateTransition.Installer, from, to, _time).Save(_config);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: could not record the installer handover: {ex.Message}");
        }
    }

    /// Read before the move: by the time the installed copy is opened, the bundles it replaces have been set aside.
    static string? ReplacedVersion(ApplicationsInstallPlan plan) =>
        plan.InstalledVersion ?? plan.Replaces.Select(root => KcapBundle.Read(root)?.Version).FirstOrDefault(v => v is not null);

    Task<bool> QuitInstalledAppAsync(string root, CancellationToken ct) =>
        InstalledAppProcesses.QuitAsync(root, _time, ct);

    static bool InstalledAppRunning(string root) => InstalledAppState(root) != false;

    static bool? InstalledAppState(string root) => InstalledAppProcesses.Find(root) is { } pids ? pids.Length > 0 : null;

    internal static InstallLocationWindow BuildInstallLocationWindow(InstallLocationKind kind, Func<Task<MoveOutcome>> move, Action quit,
            ApplicationsInstallPlan? plan = null, IReadOnlyList<string>? destinations = null,
            Func<string, ApplicationsInstallPlan>? selectDestination = null,
            string? userApplicationsDirectory = null, string? quitLabel = null, IReadOnlyCollection<string>? keepable = null) {
        var where = kind switch {
            InstallLocationKind.DmgVolume   => "kcap is running from the disk image.",
            InstallLocationKind.Translocated => "kcap is running from a temporary location.",
            InstallLocationKind.Applications or InstallLocationKind.UserApplications =>
                $"An existing kcap installation was found at {plan?.ExistingPath ?? plan?.Target}.",
            _                                => "kcap is not in your Applications folder.",
        };
        return new InstallLocationWindow(where, move, quit, plan, destinations, selectDestination,
            userApplicationsDirectory, quitLabel, keepable);
    }

    // The ONE resolve+evaluate composition (OnboardingGate.EvaluateAsync), wrapped in the
    // never-brick degrade: the verdict and the resolution come back together, so the daemon identity
    // cannot be read off a second one, and the post-wizard build re-runs this rather than reusing a
    // startup value the wizard may have invalidated.
    internal static Task<(GateResult Gate, ProfileContext? Profiles)> ResolveAndEvaluateGateAsync(
            ConfigRoot config, TokenStore tokenStore, ProfileOverrides env, LocalRoot local, TimeProvider time,
            CancellationToken ct) =>
        EvaluateGateSafelyAsync(new OnboardingGate(config, tokenStore, env, local, time).EvaluateAsync, ct);

    // An incomplete gate builds no daemon graph while the wizard owns the app, and the graph is then
    // built against a fresh resolution, because the wizard is what may have changed the answer. A
    // close that leaves local setup pending reopens the wizard instead: that graph would come up
    // over a half-installed edition. Only an install that can still be retried reopens it; one that
    // cannot hands over to the graph, which an incomplete gate brings up degraded. A quit builds nothing. Only the wizard's handoff can report a
    // lane still live, and a graph built over one must not also drive automatic actions.
    internal static async Task RunWizardThenBuildGraphAsync(
            GateResult gate, ProfileContext? profiles, bool showWizard,
            Func<GateResult, ProfileContext?, Task<bool>> runWizard,
            Func<Task<(GateResult Gate, ProfileContext? Profiles)>> reevaluate,
            Action<GateResult, ProfileContext?, bool> buildGraph, Func<bool> localSetupPending, CancellationToken shutdown,
            Func<bool>? setupCannotRetry = null) {
        var laneQuiesced = true;
        if (showWizard) {
            do {
                laneQuiesced = await runWizard(gate, profiles).ConfigureAwait(true);
                if (shutdown.IsCancellationRequested) return;
                (gate, profiles) = await reevaluate().ConfigureAwait(true);
            } while ((gate is GateResult.Incomplete { Reason: GateReason.LocalSetupPending } || localSetupPending())
                  && setupCannotRetry?.Invoke() != true && !shutdown.IsCancellationRequested);

            if (shutdown.IsCancellationRequested) return;
        }

        buildGraph(gate, profiles, laneQuiesced);
    }

    /// The install's last outcome offers neither Try again nor Back: a reopened wizard could only be quit.
    internal static bool LocalSetupCannotRetry(LocalInstallController? install) =>
        install?.Outcome is LocalInstallOutcome.Failed { Affordance: LocalInstallAffordance.Permanent or LocalInstallAffordance.Busy };

    /// <summary>
    /// Setup opens for a profile that is not set up yet, and when asked for by name. A complete profile is not
    /// reason enough, not even on the first run of a just-installed version: an update and a Repair are both
    /// that, and both find the profile exactly where the user's own setup left it. What such a profile still
    /// needs is the daemon-service offer and the adoption notices, which own that question.
    /// </summary>
    internal static bool ShouldShowWizard(GateResult gate, string[]? args) =>
        gate is GateResult.Incomplete || args?.Contains("--setup", StringComparer.Ordinal) == true;

    void ConfigureDesktopAppearance() {
        var palette = new DesktopPalette(this);
        var modernChrome = new DesktopModernChrome(this);
        var platform = PlatformSettings;
        var system = new SystemColorScheme(platform, OperatingSystem.IsLinux() ? LinuxColorScheme.PrefersDark() : null);
        var systemChanges = platform is null ? Observable.Never<Unit>() :
            Observable.FromEventPattern<PlatformColorValues>(h => platform.ColorValuesChanged += h, h => platform.ColorValuesChanged -= h)
                .Select(_ => Unit.Default).ObserveOn(RxSchedulers.MainThreadScheduler);
        var reading = new DesktopReadingResources(this);
        var contrastWatch = new SerialDisposable();
        // Look and feel, motion and contrast settle before the first paint, so the scheme paints once.
        var appearance = new DesktopAppearanceSettings(_appState, _openingDesktopAppearance, preferences => {
            reading.Apply(preferences);
            ReducedMotion.SetUserPreference(preferences.ReduceMotion);
            var highContrast = preferences.HighContrast;
            var lookAndFeel = preferences.LookAndFeel;
            void ApplyContrast() {
                var effectiveHighContrast = highContrast ||
                    platform?.GetColorValues().ContrastPreference == ColorContrastPreference.High;
                palette.SetHigherContrast(effectiveHighContrast);
                modernChrome.Apply(lookAndFeel, effectiveHighContrast);
            }
            contrastWatch.Disposable = !highContrast ? systemChanges.Subscribe(_ => ApplyContrast()) : null;
            ApplyContrast();
        }, _usage);
        var zoomWatch = _uiScale.Changes.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(reading.SetZoom);
        _colorScheme = new DesktopColorSchemeSettings(_appState, _openingDesktopColorScheme,
            palette.TryApply, () => system.IsDark, systemChanges, _usage);
        _desktopAppearance = appearance;
        _appearanceSubscription = new CompositeDisposable(system, modernChrome, contrastWatch, zoomWatch);
    }

    void BuildDaemonGraph(
            IClassicDesktopStyleApplicationLifetime desktop, DaemonMutationLane lane, OutcomeChannel channel, ILoginShellProbe probe,
            GateResult gate, ProfileContext? profiles, bool laneQuiesced) {
        var service = DaemonClientService.CreateResolved(_daemonStore, profiles?.Resolution, _time, lane.RunAsync);

        // Incomplete after the wizard (abandoned, or sign-in skipped) is the carve-out arm, and so
        // is a lane that outran the handoff cap: the graph comes up with every lifecycle
        // auto-action closed and the shim auto-offer suppressed.
        var autoActionsPermanentlyClosed = AutoActionsPermanentlyClosed(gate, laneQuiesced);

        // One LocalControlOps and one AppNotifier for the whole app: the tray menu and the
        // window rows share a single stop/open-in-web code path and a single toast/stderr channel.
        var ops      = new LocalControlOps(_daemonStore, service.DaemonName, _time);
        var notifier = new AppNotifier();

        var restartPending = new DaemonRestartPendingWatcher(
            _daemonStore, service.DaemonName, service.Status, _time, _shutdown.Token);
        restartPending.Start();
        _restartPending = restartPending;
        // The window is built before the nudge that fills this, which exists only in a run finishing an update.
        var daemonOnOtherInstall = new BehaviorSubject<DaemonOnOtherInstall?>(null);
        var daemonExit = new DaemonExitWatch(_daemonStore, service.DaemonName);
        service.Status.Subscribe(status => daemonExit.Saw(status.Identity?.Pid));
        // The surfaces show this status; the lifecycle controller keeps acting on the service's own.
        var expectedRestart = new ExpectedDaemonRestart(service.Status, restartPending.Pending, AppJustUpdated, service.RestartLoopAsync, _time,
            (expected, lasted) => LifecycleLog.Write("daemon_outage_ended", ("expected", expected ? "true" : "false"),
                ("seconds", lasted.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)), ("after_update", _postUpdate is null ? null : "true")),
            livePid: daemonExit.LivePid, appStartsDaemon: () => _postUpdate?.DaemonStopped == true);
        _expectedRestart = expectedRestart;
        var shownService = new StatusOverlayDaemonClientService(service, expectedRestart.Status);

        // BehaviorSubjects, not plain Subjects: MainWindowViewModel and TrayViewModel subscribe
        // later, and a Status/Attention call this early must not be dropped for want of a subscriber.
        var lifecycleStatus    = new BehaviorSubject<string?>(null);
        var lifecycleAttention = new BehaviorSubject<string?>(null);

        // The controller's attach subscription must be live BEFORE service.Start() begins pumping,
        // or the startup phase could miss the first terminal outcome it hinges on.
        var (lifecycle, shimOffer, consentFlip, lifecycleSurface, lifecycleProbe, lifecycleCli) = BuildLifecycleController(
            service, ops, autoActionsPermanentlyClosed,
            // One lock per lane for setting and withdrawing, so a withdrawal never erases a message set beside it.
            message => { lock (lifecycleStatus) lifecycleStatus.OnNext(message); },
            message => { lock (lifecycleAttention) lifecycleAttention.OnNext(message); },
            message => {
                lock (lifecycleStatus) if (ReferenceEquals(lifecycleStatus.Value, message)) lifecycleStatus.OnNext(null);
                lock (lifecycleAttention) if (ReferenceEquals(lifecycleAttention.Value, message)) lifecycleAttention.OnNext(null);
            },
            lane.RunAsync, profiles?.Resolution, () => lane.IsRetired(service.DaemonName) || lane.RestartRequired, lane.CliVersionAsync, probe);
        var quitDaemonStop = new QuitDaemonStop(lane, lifecycleCli, service.DaemonName, daemonExit.Read,
            new AgentResumeCheck(_daemonStore, service.DaemonName, service.Status, _time, service.Snapshots), _time);
        lifecycle.RestartExpected = () => quitDaemonStop.HoldsRecovery || expectedRestart.Expected;
        expectedRestart.QuitHoldsRecovery = () => quitDaemonStop.HoldsRecovery;
        lifecycle.RunUpdateStart = (request, ct) => lane.RunUpdateStartAsync(request, expectedRestart, ct);
        lifecycle.CheckUpdateTask = () => OperatingSystem.IsWindows() && expectedRestart.WaitingOnlyForUpdate;
        lifecycle.Start();
        _lifecycle = lifecycle;
        _ = MutationRequestFactory.TryBuild(MutationVerb.Repoint, ValidProfileName(profiles?.Resolution), profiles?.Resolution.ServerUrl,
            service.DaemonName, out var repoint);
        _adoptionDaemon = new AdoptionDaemon(repoint, () => lifecycle.LatestActivity, expectedRestart, service.RestartLoopAsync);
        _adoption?.FollowDaemon(lifecycle.Activity);
        // Subscribe-before-run doesn't matter here (Offerable replays); always started so manual install keeps working in Incomplete mode — autoOfferSuppressed skips only the dialog.
        shimOffer.Start();
        _shimOffer = shimOffer;

        consentFlip.Start();
        _consentFlip = consentFlip;

        // After the graph, never during the wizard: the first check waits its own delay, and every
        // dialog goes through the same serialized surface as the skew and shim dialogs.
        // The ready dialog's TCS resolves on the thread pool, so its accept continuation (and
        // therefore this quit) can run off the UI thread — post it back before shutting down.
        _updates = new UpdateCoordinator(_updater, lifecycleSurface, _time, quit: () => Dispatcher.UIThread.Post(() => {
                ShowUpdateClosingWindow();
                desktop.TryShutdown();
            }), _shutdown.Token,
            handingOver: HandOver(AppUpdateTransition.InApp), log: LifecycleLog, automatic: () => UpdateSettings.Read().CheckEnabled,
            daemonStop: UpdateDaemonStop.ForPlatform(OperatingSystem.IsWindows(), lane, _daemonStore, service.DaemonName, expectedRestart, _time));
        _updateCheckSubscription = _updates.CheckProgress.Subscribe(progress =>
            Dispatcher.UIThread.Post(() => ShowUpdateCheckProgress(progress)));
        _updates.Start();
        if (_updater.IsAvailable) _appMenu.SetCheckForUpdatesAction(CheckForAppUpdatesAsync);

        // Said once, here, because nothing else in the app would: the graph is up but deliberately degraded.
        AnnounceUnquiescedLane(lifecycleSurface, laneQuiesced);

        // Composition-root outcome consumer: shares lifecycle's own surface/probe/CliVersion and the lane itself, so a Takeover accept re-mutates through the same gate.
        _ = ConsumeMutationOutcomesAsync(
            channel, lifecycleSurface, lane.RunAsync, lifecycleProbe.TerminalPathAsync, () => lifecycle.CliVersion, _shutdown.Token,
            daemonVersion: () => lifecycle.AttachedDaemonVersion, attentionUntilAttached: lifecycle.AttentionUntilAttached,
            replacementCliVersion: lane.CliVersionAsync);

        service.Start();
        _service = service;

        var ticker = new UiTicker();
        _pause = new PauseController(ops, notifier.Notify, _shutdown.Token);
        // ConfirmForceStopAsync reads _coordinator at INVOCATION time (a captured field, not
        // a captured value) — safe even though _coordinator is still null right here, because
        // nothing can trigger a protected-kind stop before ShowMainWindow below assigns it.
        var opener = new ShellUrlOpener();
        // Built here rather than with the other server clients below because a remote stop goes
        // over the hub: the lane must exist before the service that calls it. Start() still runs
        // down there, with the rest of the server graph.
        var serverLane = new ServerConnectionService(profiles, ServerCredentials(profiles), _time, _localRoot, LifecycleLog.Write);
        var actions = new AgentActionService(
            ops, notifier, opener, service.Snapshots, _shutdown.Token, ConfirmForceStopAsync,
            fallbackServerUrl: profiles?.Resolution.ServerUrl, lane: serverLane);

        // One instance: the prompt window factory nudges it on every conclusive ack and
        // MainWindowViewModel renders it.
        var activity = new ActivityViewModel(
            () => ConsentDecisionLogReader.ReadTail(_daemonStore, service.DaemonName, 200),
            () => ActivityStatKey(_daemonStore, service.DaemonName), ticker);
        _activity = activity;
        var launchApprovals = new LaunchApprovalsCoordinator(activity);
        _launchApprovals = launchApprovals;
        _menuBar?.SetLaunchApprovalsAction(launchApprovals.Show);

        // The prompt window is built per raise, never here: the coordinator owns its lifetime
        // and each window gets its own ViewModel over the one shared service.
        var consent = new ConsentService(
            service, ops, ticker, ct => ConsentSubscription.RunAsync(_daemonStore, service.DaemonName, ct),
            _time, _shutdown.Token);
        _consent = consent;

        _promptCoordinator = new ConsentPromptCoordinator(consent, () => new ConsentPromptWindow {
            DataContext = new ConsentPromptViewModel(
                consent, notifier, ticker, _time, _shutdown.Token, activity.RequestRefresh),
            Notifier = notifier,
        });

        // One launch client and one work-context source for the app, not one per window the
        // coordinator builds — each owns a live transport, and only a held instance can be
        // disposed at teardown.
        var workContext = new ServerWorkContextSource(_config, profiles, _serverEnv, _machineEnv, localRoot: _localRoot);
        var pullRequests = new ServerPullRequestSource(_config, profiles, _serverEnv, _machineEnv, _time, localRoot: _localRoot);
        var plans = new ServerPlanSource(_config, profiles, _serverEnv, _machineEnv, localRoot: _localRoot);
        var wakeUpSource = new ServerWakeUpSource(_config, profiles, _serverEnv, _machineEnv, localRoot: _localRoot);
        var planArtifacts = new ServerPlanArtifactSource(_config, profiles, _serverEnv, _machineEnv, localRoot: _localRoot,
            viewerName: ServerPlanArtifactSource.StoredSignInName(_foreignHttp.GetRequiredService<TokenStore>(), profiles));
        var senders = new ServerMessageSenderSource(_config, profiles, _serverEnv, _machineEnv, localRoot: _localRoot);
        var ghRunner = new ProcessRunner(_time);
        var gh = new GitHubCliRunner(ghRunner, OperatingSystem.IsWindows() ? null : new LoginShellProbe(ghRunner, Environment.GetEnvironmentVariable), Environment.GetEnvironmentVariable);
        var serverClients = new ServerClients(serverLane, workContext, pullRequests, plans, planArtifacts, senders, wakeUps: wakeUpSource);

        var localMachine = new LocalMachine(new MachineId(_config));
        var sessionHttp = ServerHttp(profiles);
        serverLane.LaunchFailureDetailsFetch = ServerLaunchFailureHttp.Details(sessionHttp, profiles);
        var remoteAgents = new RemoteAgentsService(
            serverLane, RemoteAgentsService.HttpFetch(sessionHttp, profiles),
            postRename: RemoteAgentsService.HttpRename(sessionHttp, profiles),
            time: _time,
            onUnauthorized: serverLane.ParkSignedOut);
        var sessions = new ServerSessionsService(
            serverLane, ServerSessionsService.HttpFetch(sessionHttp, profiles), ServerSessionsService.HttpOwners(sessionHttp, profiles),
            _time, onUnauthorized: serverLane.ParkSignedOut, fetchSummary: ServerSearchHttp.Summary(sessionHttp, profiles),
            fetchHandoffContext: ServerSearchHttp.HandoffContext(sessionHttp, profiles));
        var repoIdentity = new RepoIdentityResolver();
        var directory = new AgentDirectory(
            service, remoteAgents, serverLane, repoIdentity, GitRepository.ResolveMainRepoRoot,
            () => localMachine.Id, profiles?.Resolution.ServerUrl, _time, sessions,
            localStarting: expectedRestart.Starting,
            resumingAgents: () => DaemonResumeLedger.ResumingAgents(_daemonStore, service.DaemonName));
        _remoteAgents = remoteAgents;
        _sessions = sessions;
        _directory = directory;
        // Registration order is precedence: local CLI readers before the server.
        var readers = new PullRequestReaderRegistry(new ListedPullRequestSource(pullRequests, directory),
            [_gh = new GitHubCliReaderProvider(gh, _time), new ServerReaderProvider(pullRequests)], _time);
        var railPreferences = new RailPreferencesStore(_appState);

        // The launcher's model dropdown, fetched once from the server (same catalog the web UI
        // uses). Best-effort: a miss leaves the curated per-vendor fallback in place.
        var modelCatalog = new ServerVendorModelCatalog(ServerVendorModelCatalog.HttpFetch(sessionHttp, profiles));
        _modelCatalog = modelCatalog;
        _ = modelCatalog.LoadAsync(_shutdown.Token);
        var sessionModels = SessionModelCatalog.Observe(modelCatalog.Catalog, service.Snapshots, remoteAgents.Daemons);

        var reportCliSetup = ServerCliSetupReport.Sender(sessionHttp, profiles, ReportedCliVersion);
        _ = reportCliSetup(_shutdown.Token);

        // After the directory, which feeds it the session→agent map: a server-lane item names a
        // session, and only that map turns it into the agent whose card it belongs on.
        var readSubagent = ServerSessionHttp.SubagentEventsReader(sessionHttp, profiles);
        var readEvents = ServerSessionHttp.SessionEventsReader(sessionHttp, profiles);
        var readPending = ServerSessionHttp.PendingInterruptsReader(sessionHttp, profiles);
        var readSummary = ServerSearchHttp.Summary(sessionHttp, profiles);
        bool? listedEnded(string sessionId) {
            var rows = directory.Rows.Items.Where(r => r.SessionId == sessionId).ToList();
            return rows.Count == 0 ? null : rows.All(r => r.IsEndedSession);
        }
        var uploader = new ServerAttachmentUploader(sessionHttp, profiles);
        var promptImages = new PromptImageFiles(ServerSessionHttp.BlobReader(sessionHttp, profiles, _time));
        var heldMessages = new HeldMessagesApi(sessionHttp, profiles);
        var permissions = new PermissionService(
            service, ops, ct => PermissionSubscription.RunAsync(_daemonStore, service.DaemonName, ct),
            _time, _shutdown.Token, ServerSessionHttp.Responder(sessionHttp, profiles),
            sessionAgents: directory.SessionAgents);
        _permissions = permissions;
        var accounts = new AccountsService(service, ct => AccountsSubscription.RunAsync(_daemonStore, service.DaemonName, ct), _time, _shutdown.Token);
        _accounts = accounts;
        lane.AccountsRevisionReached = (revision, ct) => accounts.ReachedAsync(revision, TimeSpan.FromSeconds(10), ct);
        var sessionAccess = new SessionAccessService(serverLane, _time);
        var permissionFeed = new ServerPermissionFeed(
            serverLane, sessionAccess, permissions, new SessionInterruptLog(readEvents, serverLane, readSummary, listedEnded, readPending),
            directory.VendorOfSession, _time);
        // A pending ping is evidence the listing and summary can trail, so neither answers for it.
        var attention = new SessionAttentionTracker(serverLane, new SessionInterruptLog(readEvents, serverLane, readPending: readPending), _time);
        _sessionAccess = sessionAccess;
        var appSubject = SignedInSubject.From(serverLane.Status);
        var readingSubject = appSubject.Replay(1).RefCount();
        var remoteTranscripts = new RemoteTranscriptCache(readingSubject, sessionAccess.Transitions);
        _remoteTranscripts = remoteTranscripts;
        // Sessions the rail hides, or every session while the main window is hidden, are not read: nothing would show their PRs.
        var railShown = new ReplaySubject<Func<AgentRow, bool>>(1);
        var mainWindowShown = new BehaviorSubject<bool>(false);
        var pullRequestTones = new PullRequestToneCache(directory, readers, TimeProvider.System,
            PullRequestToneCache.RowsShownWhile(mainWindowShown, railShown));
        _pullRequestTones = pullRequestTones;
        var pendingWakeUps = new PendingWakeUps(directory, wakeUpSource, _time, serverClients.SignInCompleted);
        _pendingWakeUps = pendingWakeUps;
        var githubLinks = _githubLinks = new GitHubLinkStatuses(new GitHubCliLinkLookup(gh, _gh, _time).LookUpAsync, _time,
            RxSchedulers.MainThreadScheduler, pullRequestTones.Summaries);
        _permissionFeed = permissionFeed;
        _attention = attention;

        // Only now: the lane's permission, elicitation and settlement streams are hot and replay
        // nothing, so anything pushed before the feed and the tracker are subscribed is lost.
        serverLane.Start();

        var unopenedAttention = attention.SessionsWithAttention
            .CombineLatest(sessionAccess.EstablishedSessions, _openSessions, PendingAttention.Unopened)
            .Replay(1).RefCount();
        var agentsWithPending = permissions.AgentsWithPending.CombineLatest(
            unopenedAttention, directory.SessionAgents, PendingAttention.Agents);

        // The signed-in user's own id (JwtClaims sub claim), read fresh per call — never cached,
        // since a re-auth or profile switch must be reflected on the very next read.
        var credentials = ServerCredentials(profiles);
        Func<CancellationToken, Task<string?>> viewerId = async ct => {
            if (credentials is null) return null;
            var token = (await credentials.ResolveAsync(ct).ConfigureAwait(false)).Bearer;
            return token is null ? null : JwtClaims.TryGetString(token, "sub");
        };

        ILaunchClient launch = serverLane;
        _serverClients = serverClients;
        // The single restart trigger for a completed sign-in — RestartAsync serializes rather
        // than coalesces, so RefreshAfterReauthAsync deliberately does not also await it. The model
        // catalog reloads here too: the endpoint needs auth, so a signed-out start left it empty and
        // only a successful sign-in can fill it.
        // Before any pane's own sign-in handler, which runs on the UI thread after this.
        var pullRequestSnapshots = new LastReads<PullRequestSnapshot>();
        serverClients.SignInCompleted.Subscribe(signedIn => {
            pullRequestSnapshots.Clear();
            _ = serverLane.RestartAsync();
            _ = modelCatalog.LoadAsync(_shutdown.Token);
            _ = reportCliSetup(_shutdown.Token);
        });

        // One attach client per attempt, dialed at the daemon's own control socket.
        var attachFactory = CoreTerminalAttachClient.Factory(() => _daemonStore.SocketPath(service.DaemonName));
        var isLocalServer = IsLocalServer(profiles?.Resolution.ServerUrl, _localRoot);
        var requestSignIn = SignInRequestFor(isLocalServer, () => {
            // Reachable in the carve-out arm (gate Incomplete after an abandoned wizard), where the
            // rail can show disconnected with no server to re-auth against.
            if (profiles?.Resolution.ServerUrl is not { } serverUrl || !OnboardingGate.ValidServerUrl(serverUrl)) {
                notifier.Notify("No server is configured. Run kcap setup first.");
                return;
            }
            OpenSignInDialog(profiles.Name, serverUrl, refreshAppState: true);
        });
        // The bundled CLI's own coordinator, never a hook: the stack follows the CLI this app ships.
        // The upgrade, a search change and the Background intelligence tab all reach the server, which the first two restart,
        // so each holds the others off; all start on the UI thread.
        LocalSearchController? localSearch = null;
        var localUpgrade = isLocalServer
            ? new LocalUpgradeController(() => lifecycleCli, action => Dispatcher.UIThread.Post(action),
                held: () => localSearch?.Running == true || _intelligenceSettings?.Busy == true)
            : null;
        _localUpgrade = localUpgrade;
        localSearch = localUpgrade is null ? null
            : new LocalSearchController(() => lifecycleCli, action => Dispatcher.UIThread.Post(action),
                held: () => localUpgrade.Running || _intelligenceSettings?.Busy == true);
        _localSearch = localSearch;
        Func<CancellationToken, Task<EmbeddingHealthAnswer?>>? localEmbeddingHealth = profiles?.Resolution.ServerUrl is { Length: > 0 } localUrl
            ? ct => EmbeddingHealthAnswer.ReadAsync(localUrl, ct)
            : null;
        var localStack = localUpgrade is null ? null : new LocalStackViewModel(
            () => LocalEndpoints.Read(_localRoot).Active?.Version, serverLane.Status, localUpgrade, lifecycleCli.LocalStartAsync,
            () => serverLane.RestartAsync(), _shutdown.Token, searchChange: localSearch) {
            Reinstall = () => _ = RestartForSetupAsync(desktop),
            Search = localSearch is null ? null : new LocalSearchViewModel(
                () => LocalEmbeddingFile.Read(_localRoot), ct => LocalBuiltinOffer.LookupAsync(_localRoot, ct), serverLane.Status, localSearch, localUpgrade, () => serverLane.RestartAsync(),
                _shutdown.Token, openSettings: _openSearchSettings, builtinModelReady: () => LocalBuiltinOffer.InstalledModelReady(_localRoot),
                readHealth: localEmbeddingHealth,
                readIntelligenceVendor: async ct => await lifecycleCli.LocalIntelligenceStatusAsync(ct) is IntelligenceSettingsOutcome.Read { Settings: var read }
                    ? read.Vendor
                    : null),
        };
        _localStack = localStack;
        IObservable<bool>? stackOwnsStart = null;
        if (localStack is not null) stackOwnsStart = localStack.WhenAnyValue(x => x.SuppressesServerStart);
        var localServer = new LocalServerRecoveryViewModel(
            serverLane.Status, isLocalServer, lifecycleCli.LocalStartAsync, () => serverLane.RestartAsync(), _shutdown.Token,
            busy: stackOwnsStart,
            // A Windows supervisor relaunches a server that cannot yet listen; only kcap local status hears from it.
            readCondition: OperatingSystem.IsWindows()
                ? LocalServerRecoveryViewModel.PreferStatus(lifecycleCli.LocalStatusAsync, ct => LocalServerConditions.ReadAsync(_localRoot, ct))
                : ct => LocalServerConditions.ReadAsync(_localRoot, ct),
            canStart: OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() || OperatingSystem.IsWindows());
        _localServer = localServer;
        var webWorkspace = new WebWorkspaceViewModel(profiles?.Resolution.ServerUrl, opener, notifier.Notify,
            _shutdown.Token, localServer);
        _webWorkspace = webWorkspace;

        var feedbackTrailer = FeedbackTrailerFeed(service, CapacitorVersion.CurrentDisplay(), () => lifecycle.CliVersion);
        // A resolved server and nothing more — deliberately wider than Settings, which also needs a
        // profile name for its store.
        var feedbackApi = sessionHttp is null ? null : _serverHttp!.GetRequiredService<IFeedbackApi>();
        // A local installation has no support intake, so its reports go out as email drafts.
        Func<FeedbackSubmission, FeedbackMailOutcome>? feedbackMail = isLocalServer
            ? s => FeedbackMail.Send(s, SystemBrowser.Instance, Clipboard.TryCopy)
            : null;
        Action<FeedbackCategory, string?>? openFeedback = feedbackApi is null
            ? null
            : (category, message) => OpenFeedback(feedbackApi, feedbackTrailer, requestSignIn, category, message, feedbackMail);
        _menuBar?.SetFeedbackAction(openFeedback is null ? null : category => openFeedback(category, null));

        var readingPositions = _chatReadingPositions =
            profiles?.Resolution is { ProfileName: { Length: > 0 } readingProfile, ServerUrl: { Length: > 0 } readingServer }
                ? new ChatReadingPositions(_appState, RailPreferencesStore.ProfileKey(ServerIdentity.Canonicalize(readingServer) ?? readingServer, readingProfile),
                    ChatReadingPositions.Readers(profiles.Resolution.SendsNoBearer, readingSubject))
                : null;
        string? signedInAs = null;
        appSubject.Subscribe(subject => signedInAs = subject);
        // The daemon renames as its own account, so it must be the app's account on the app's server.
        var localRenameReady = false;
        Observable.CombineLatest(
                service.Status.Select(s => s.State == AttachState.Connected && s.Capabilities?.Contains(RenameWire.Capability) == true),
                directory.LocalDaemonOnAppServer,
                service.Snapshots.Select(s => s.Daemon.UserSubject).StartWith((string?)null),
                appSubject,
                (capable, onAppServer, daemonSubject, viewer) => capable && onAppServer && viewer is not null && daemonSubject == viewer)
            .Subscribe(ready => localRenameReady = ready);
        // The server re-checks ownership; this only avoids offering a rename it would refuse.
        bool CanRenameSession(AgentRow row) => row.Origin switch {
            AgentOrigin.Local => localRenameReady,
            AgentOrigin.Server => row.OwnerIsViewer == true || (signedInAs is not null && row.OwnerUserId == signedInAs),
            AgentOrigin.Remote => signedInAs is not null && row.OwnerUserId == signedInAs,
            _ => false,
        };
        // A live local agent renames through its daemon, whose title loop would otherwise put the old title back.
        async Task<SessionRenameResult> RenameSessionAsync(AgentRow row, string title, CancellationToken ct) {
            if (row.Origin == AgentOrigin.Local) {
                var ack = await ops.RenameSessionAsync(new SessionRenameDto(row.Id, title, signedInAs), ct);
                return new SessionRenameResult(ack.Ok, ack.Title, ack.Ok ? null : ack.Reason);
            }
            var result = await remoteAgents.RenameAsync(row.Id, row.SessionId!, title, ct);
            if (result.Applied) sessions.ApplyRename(row.SessionId!, result.Title is { Length: > 0 } shown ? shown : title);
            return result;
        }
        var commands = new SessionRunActivity((key, report, ended, handoff) =>
            new SessionRunMonitor(key, report, ended, service, directory, sessionAccess, readEvents, serverLane, _time, handoff));
        _commands = commands;
        Action linkGitHub = () => {
            if (profiles?.Resolution.ServerUrl is { Length: > 0 } url)
                LinkPolicy.Open(opener, url.TrimEnd('/') + "/auth/github-link/start");
        };
        // Workspace links only: the explicit "Open in web" actions keep the browser.
        var workspaceOpener = new AgentLinkOpener(opener, profiles?.Resolution.ServerUrl,
            agentId => _coordinator?.Window?.DataContext is MainWindowViewModel vm
                && vm.OpenSession(AgentLinkLabels.HeldIdOf(directory.Rows, agentId) ?? agentId));
        var pageLinks = new PageLinkRouter(() => profiles?.Resolution.ServerUrl);
        WatchDesktopExperiment(ExperimentalFeatures.UnifiedPullRequestReader, profiles?.Resolution.ProfileName, PullRequestReaderHost.UnifiedReaderResource);
        var webView = new WebViewAvailability();
        // Desktop-only switches used to be saved per profile; the profile the app opened on sets them for all.
        if (profiles?.Resolution.ProfileName is { Length: > 0 } openedProfile) _ = AdoptAppWideExperimentsAsync(openedProfile);
        WatchDesktopExperiment(ExperimentalFeatures.ChatTurnNavigator, profiles?.Resolution.ProfileName, ChatTabView.TurnNavigatorResource);
        var launcherNextWork = new ExperimentalSwitch(new ExperimentalSettingsStore(_config), profiles?.Resolution.ProfileName, ExperimentalFeatures.LauncherNextWork);
        var simplifiedSidebar = new ExperimentalSwitch(new ExperimentalSettingsStore(_config), profiles?.Resolution.ProfileName, ExperimentalFeatures.SimplifiedSidebar);
        var drafts = new ComposerDrafts();
        var chatMarksOn = new ExperimentalSwitch(new ExperimentalSettingsStore(_config), profiles?.Resolution.ProfileName, ExperimentalFeatures.ChatMarks);
        _chatMarksFiles = new ChatMarksFiles(_config.Path("chat-marks"));
        var chatMarks = new ChatMarks(_chatMarksFiles);
        // Off, a chat shows no topic or bookmark controls and its saved marks stay on disk unread.
        ChatMarks? ChatMarksIfOn() => chatMarksOn.IsOn ? chatMarks : null;
        var finds = new ChatFindMemory();
        var workContextLayout = new WorkContextLayout();
        var transcripts = new LocalTranscripts();
        var readings = new AccountReadings(accounts.Snapshot, remoteAgents.DrawableDaemonAccounts, UsageClock.Create(_time));
        _usageClock = readings.Clock;
        var handoffOutcomes = new HandoffOutcomeReader(service, ops, _time, new HandoffOutcomeDismissals(_appState));
        var pickers = new ComposerPickers(
            new FileCatalog(new ProcessRunner(_time), _userHome, _shutdown.Token),
            new CommandCatalog(ops, shownService.Status, new HarnessCommandProbes(_userHome, _time, _shutdown.Token), _shutdown.Token));
        var workItems = sessionHttp is null || profiles is null || string.IsNullOrEmpty(profiles.Resolution.ServerUrl)
            ? null : new WorkItemPageApi(sessionHttp, profiles);
        Action<string>? openWorkItem = workItems is null ? null : id => OpenWindow()?.OpenWorkItemCommand.Execute(id).Subscribe();
        // The shown status: a planned restart must read as one in the workspace too, not as a dead daemon.
        WorkspaceViewModel BuildWorkspace(string agentId) => new(
            agentId, shownService, actions, attachFactory, () => XtermTerminalSurface.ForLocalPane(PtyDumpPath), _time, workspaceOpener, permissions,
            workContext, ops, uploader,
            requestSignIn: requestSignIn, signInCompleted: serverClients.SignInCompleted, pullRequests: readers,
            linkGitHub: linkGitHub,
            access: sessionAccess, localDaemonOnAppServer: directory.LocalDaemonOnAppServer, directory: directory, plans: plans, planArtifacts: planArtifacts,
            commands: commands, drafts: drafts, finds: finds, inputSending: attention.ReplySending,
            resumeLedger: id => ResumeLedgerStore.For(_daemonStore, service.DaemonName).TryRead(id),
            pullRequestSnapshots: pullRequestSnapshots, transcripts: transcripts,
            pullRequestLinksChanged: pullRequestTones.Refresh, pullRequestRevealed: pullRequestTones.Observe, readings: readings, senders: senders,
            appSubject: appSubject, notifier: notifier, serverLane: serverLane.Status, workContextLayout: workContextLayout,
            handoffOutcomes: handoffOutcomes, pageContent: planArtifacts, pageLinks: pageLinks, webView: webView,
            pickers: pickers,
            models: sessionModels, workItems: workItems, openWorkItem: openWorkItem, wakeUps: pendingWakeUps, chatMarks: ChatMarksIfOn(),
            readingPositions: readingPositions, usage: _usage);
        // The origin lookup below and this call are two reads of a cache the directory's own
        // background recompute mutates, so the row can be gone by the time this runs: no row, no
        // host, and the click opens nothing.
        RemoteSessionViewModel? BuildRemote(string agentId) =>
            directory.Rows.Lookup($"remote:{agentId}") is { HasValue: true, Value: var row }
                ? new RemoteSessionViewModel(row, directory, sessionAccess, permissions, actions, serverLane, readEvents, workspaceOpener, _time, workContext,
                    () => new XtermTerminalSurface(80, 24, PtyDumpPath), planArtifacts, commands,
                    pullRequests: readers, requestSignIn: requestSignIn, linkGitHub: linkGitHub,
                    signInCompleted: serverClients.SignInCompleted, plans: plans, drafts: drafts, finds: finds, inputSending: attention.ReplySending,
                    pullRequestSnapshots: pullRequestSnapshots, pullRequestLinksChanged: pullRequestTones.Refresh, pullRequestRevealed: pullRequestTones.Observe, readSubagent: readSubagent, transcripts: remoteTranscripts,
                    readings: readings, senders: senders, remoteAgents: remoteAgents, notifier: notifier, appSubject: appSubject,
                    serverSessions: sessions, workContextLayout: workContextLayout, localMachine: localMachine, handoffOutcomes: handoffOutcomes,
                    heldMessages: heldMessages, pageContent: planArtifacts, pageLinks: pageLinks, webView: webView,
                    retryConnection: () => serverLane.RestartAsync(), localServer: localServer,
                    uploader: uploader, models: sessionModels, wakeUps: pendingWakeUps, chatMarks: ChatMarksIfOn(), promptImages: promptImages, readingPositions: readingPositions,
                    usage: _usage, workItems: workItems, openWorkItem: openWorkItem)
                : null;
        // One for the app's life: a failed hand-off's draft outlives the composer that sent it.
        var handoffDrafts = new HandoffDrafts(serverLane.LaunchFailures, directory, _time);
        _handoffDrafts = handoffDrafts;
        var checkouts = new LocalCheckoutFinder(repoIdentity);
        var knownRepos = new RepoPathStore(_config, _time);
        async Task<IReadOnlyList<string>> HandoffCandidatesAsync(CancellationToken ct) {
            var remembered = (await _appState.LoadAsync()).HarnessByRepo?.Keys ?? [];
            var known = await knownRepos.GetSortedPathsAsync();
            var agents = service.Agents.Items.Select(a => a.RepoPath).OfType<string>().Where(p => p.Length > 0);
            return [.. remembered, .. known, .. agents];
        }
        MainWindowViewModel? OpenWindow() => _coordinator?.Window?.DataContext as MainWindowViewModel;
        HandoffComposerViewModel BuildHandoff(AgentRow row) => new(
            HandoffComposerViewModel.SourceOf(row), service, launch, sessions, ops, checkouts, HandoffCandidatesAsync,
            handoffDrafts, serverLane.Status, uploader, directory,
            navigationGeneration: () => OpenWindow()?.NavigationGeneration ?? 0,
            openSessionIfCurrent: (agentId, origin, generation) => OpenWindow()?.OpenSessionIfCurrent(agentId, origin, generation),
            closeFailedLaunch: agentId => OpenWindow()?.CloseFailedLaunch(agentId),
            // Unconditional: the failed launch's close has just moved the navigation generation on.
            reopenSource: (sessionId, presentation) =>
                OpenWindow() is { } window ? window.ReopenServerSessionAsync(sessionId, presentation) : Task.FromResult(false),
            notifier: notifier, appServerUrl: profiles?.Resolution.ServerUrl,
            modelCatalog: modelCatalog.Catalog, onUnauthorized: serverLane.ParkSignedOut, time: _time,
            localMachineId: () => localMachine.Id, accounts: readings, accountMemory: _appState, pickers: pickers, shutdown: _shutdown.Token);
        // A session the server lists with no daemon behind it: read-only, so no terminal surface.
        RemoteSessionViewModel? BuildServer(string sessionId) =>
            directory.Rows.Lookup($"server:{sessionId}") is { HasValue: true, Value: var row }
                ? new RemoteSessionViewModel(row, directory, sessionAccess, permissions, actions, serverLane, readEvents, workspaceOpener, _time, workContext,
                    surfaceFactory: null, planArtifacts, commands,
                    pullRequests: readers, requestSignIn: requestSignIn, linkGitHub: linkGitHub,
                    signInCompleted: serverClients.SignInCompleted, plans: plans, drafts: drafts, finds: finds, inputSending: attention.ReplySending,
                    pullRequestSnapshots: pullRequestSnapshots, pullRequestLinksChanged: pullRequestTones.Refresh, pullRequestRevealed: pullRequestTones.Observe, readSubagent: readSubagent, transcripts: remoteTranscripts,
                    readings: readings, remoteAgents: remoteAgents, notifier: notifier, appSubject: appSubject, serverSessions: sessions,
                    workContextLayout: workContextLayout, handoff: BuildHandoff, localMachine: localMachine,
                    handoffOutcomes: handoffOutcomes, pageContent: planArtifacts, pageLinks: pageLinks, webView: webView,
                    retryConnection: () => serverLane.RestartAsync(), localServer: localServer,
                    models: sessionModels, wakeUps: pendingWakeUps, chatMarks: ChatMarksIfOn(), promptImages: promptImages, readingPositions: readingPositions,
                    usage: _usage, workItems: workItems, openWorkItem: openWorkItem)
                : null;

        // Windows hides the main window to the notification area on close, where nothing else says kcap is still there.
        _closeToTrayHint = OperatingSystem.IsWindows()
            ? new CloseToTrayHint(_appState,
                // Only Allowed: an access that cannot tell may have no toast to show, and the tooltip is never lost.
                async () => _notificationSink is not null && _notificationAccess is { } access
                    && await access.GetAsync() == DesktopNotificationAccess.Allowed,
                notification => _notificationSink?.Show(notification, _ => _coordinator?.ShowMainWindow(AppOpenEntry.Notification)))
            : null;
        var chatWarmup = _chatWarmup = new ChatViewWarmup(permissions, opener, _time, ChatViewWarmup.EnabledByEnvironment);
        _coordinator = new MainWindowCoordinator(
            () => TrackStartupMarks(() => TrackNoticeWindow(notifier, TrackViewedAgent(BuildAndShowMainWindow(
                shownService, _config, _appState, actions, notifier, ticker,
                _shutdown.Token, activity, launch, _time, lifecycle.StartActionAsync,
                lifecycleStatus, _navigation, _workspaceTeardown.Track, BuildWorkspace,
                // The tenant slug the rail footer shows — profiles are named after it at sign-in.
                tenantName: profiles?.Resolution?.ProfileName, agentsWithPending: agentsWithPending,
                agentsAwaitingAnswer: permissions.AgentsAwaitingAnswer, agentsRunningWork: commands.Running,
                requestSignIn: requestSignIn,
                lifecycleAttention: lifecycleAttention, identityReport: lifecycle.IdentityReport,
                pullRequestSummaries: pullRequestTones.Summaries, wakeUps: pendingWakeUps.Changes, railShown: railShown, githubLinks: githubLinks,
                directory: directory, remoteAgents: remoteAgents, lane: serverLane, localAccounts: accounts.Snapshot, readings: readings,
                viewerId: viewerId, localMachineId: () => localMachine.Id, restartPending: restartPending.Wait,
                daemonOnOtherInstall: daemonOnOtherInstall,
                // A row present on both lanes is the local one: the local socket is the richer
                // workspace, and the directory only keeps both rows when the twin is unproven.
                originOf: id => directory.Rows.Lookup($"local:{id}").HasValue || directory.Rows.Lookup($"pending:{id}").HasValue ? AgentOrigin.Local
                    : directory.Rows.Lookup($"remote:{id}").HasValue ? AgentOrigin.Remote
                    : directory.Rows.Lookup($"server:{id}").HasValue ? AgentOrigin.Server
                    : null,
                remoteWorkspaceFactory: BuildRemote, serverWorkspaceFactory: BuildServer,
                sessions: sessions, railPreferences: railPreferences, profileName: profiles?.Name,
                mainSessions: new WorkItemMainSessions(_appState,
                    workItems is null ? null : (workItemId, sessionId) => workItems.RemoveSessionAsync(workItemId, sessionId, CancellationToken.None)),
                readProjects: ServerProjectsHttp.Reader(sessionHttp, profiles),
                readWorkItems: ServerWorkItemsHttp.Reader(sessionHttp, profiles),
                workItemPages: workItems, renameSession: RenameSessionAsync, canRenameSession: CanRenameSession, pageContent: planArtifacts, webView: webView,
                modelCatalog: modelCatalog.Catalog, sessionModels: sessionModels, uploader: uploader, appServerUrl: profiles?.Resolution.ServerUrl,
                openFeedback: openFeedback, settingsAction: _appMenu.SettingsAction,
                adopt: TakeAdoptableWindow(), state: TakeStartupState(), show: !_holdingMainWindow,
                requestSetup: () => _ = RestartForSetupAsync(desktop),
                historyImport: _settingsImports.LastOrDefault() ?? _historyImport?.Run,
                backgroundPriority: lifecycle.BackgroundPriority, reloadState: lifecycle.ReloadState,
                isReloading: lifecycle.IsReloading, reloadDaemon: lifecycle.ReloadServiceAsync,
                movingToWindowsService: lifecycle.IsMovingToWindowsService,
                repairDaemon: lifecycle.RepairAsync, repairOffer: lifecycle.RepairOffer,
                localServer: localServer, localStack: localStack, uiScale: _uiScale, usageNotice: _usageNotice,
                web: webWorkspace, openLaunchApprovals: launchApprovals.Show,
                search: string.IsNullOrEmpty(profiles?.Resolution.ServerUrl) ? null : ServerSearchHttp.Search(sessionHttp, profiles),
                harnessesSettingsAction: _openHarnessesSettings,
                newHarnesses: NewHarnessesFeed.Poll(HarnessRegistry.FromEnvironment(_userHome), new HarnessOfferStore(_config, _time), _time),
                nextWork: string.IsNullOrEmpty(profiles?.Resolution.ServerUrl) ? null : new NextWorkApi(sessionHttp, profiles),
                openUrl: url => LinkPolicy.Open(opener, url), pickers: pickers, sessionCli: lifecycleCli,
                nextWorkEnabled: () => launcherNextWork.IsOn,
                simplifiedSidebarEnabled: () => simplifiedSidebar.IsOn,
                inbox: string.IsNullOrEmpty(profiles?.Resolution.ServerUrl) ? null : new InboxApi(sessionHttp, profiles),
                inboxSignInCompleted: serverClients.SignInCompleted,
                nextWorkSwitchMayChange: _experimentalSaved.Merge(
                    WindowBase.IsActiveProperty.Changed.Where(change => change.NewValue.GetValueOrDefault()).Select(_ => Unit.Default)),
                usage: _usage)))),
            releaseWorkspace: window => {
                if (ReferenceEquals(_coordinator?.Window, window)) mainWindowShown.OnNext(false);
                (window.DataContext as MainWindowViewModel)?.CloseWorkspace();
            },
            parkWorkspace: window => (window.DataContext as MainWindowViewModel)?.ParkWorkspace(),
            restoreWorkspace: window => (window.DataContext as MainWindowViewModel)?.RestoreParkedWorkspace(),
            onHidden: () => {
                mainWindowShown.OnNext(false);
                _ = _closeToTrayHint?.OnHiddenAsync();
            },
            onShown: () => {
                mainWindowShown.OnNext(true);
                _closeToTrayHint?.OnShown();
                if (!_holdingMainWindow && _coordinator?.Window is { } shown) chatWarmup.Shown(shown);
            },
            usage: _usage);
        // A shutdown that started before this continuation resumed already ran its first
        // pass against a null coordinator, so a window built now must never be
        // close-protected (BeginShutdownPass's rule 1 is the general defense; this is the
        // by-construction one, and it is why the window below cannot even briefly intercept).
        _coordinator.QuitInProgress = _shutdownStarted;
        var componentsOwed = AppComponentStamp.Owed(_config, CapacitorVersion.CurrentDisplay());
        _postUpdate ??= InferUpdate(isLocalServer && localUpgrade is not null && componentsOwed);
        // A launch that finishes an update opens on its progress; the main window follows once that settles.
        _holdingMainWindow = _postUpdate is not null && !_shutdownStarted;
        if (_holdingMainWindow) {
            _coordinator.Prepare();
            // A setup window adopted as the main window is already on screen; it waits for the hand-over too.
            _coordinator.Window?.Hide();
        } else {
            _coordinator.ShowMainWindow(AppOpenEntry.Launch);
            _updateHandedOver.TrySetResult();
        }
        desktop.MainWindow = _coordinator.Window;
        // BuildAndShowMainWindow constructs Home and the rail itself (over the same `service`), so
        // they are read back off the window's DataContext for disposal.
        _home = (_coordinator.Window?.DataContext as MainWindowViewModel)?.Home;
        _rail = (_coordinator.Window?.DataContext as MainWindowViewModel)?.Rail;

        bool HoldsAgent(string rowId) =>
            directory.Rows.Lookup($"local:{rowId}").HasValue || directory.Rows.Lookup($"pending:{rowId}").HasValue
         || directory.Rows.Lookup($"remote:{rowId}").HasValue;
        bool Holds(string rowId) => HoldsAgent(rowId) || directory.Rows.Lookup($"server:{rowId}").HasValue;
        bool OpenInMainWindow(Func<MainWindowViewModel, bool> open) {
            if (_shutdownStarted || _coordinator is not { } shownBy) return false;
            var opened = false;
            shownBy.ShowMainWindow(AppOpenEntry.Other, window => opened = window.DataContext is MainWindowViewModel main && open(main));
            return opened;
        }
        _ = OpenAppLinksAsync(new AppLinkRouter(opener, () => profiles?.Resolution.ServerUrl,
            tryOpenSession: id => Holds(id) && OpenInMainWindow(vm => vm.OpenSession(id)),
            tryOpenServerSession: id => OpenInMainWindow(vm => vm.OpenSession(id, AgentOrigin.Server)),
            tryOpenAgent: agentId => {
                var id = AgentLinkLabels.HeldIdOf(directory.Rows, agentId) ?? agentId;
                return HoldsAgent(id) && OpenInMainWindow(vm => vm.OpenSession(id));
            }));

        var localSkipped = new BehaviorSubject<bool>(false);
        if (!_shutdownStarted) _ = SettleComponentsAsync(localUpgrade, isLocalServer, () => localSkipped.OnNext(true));
        if (!_shutdownStarted
         && StaleDaemonNudge.TargetVersion(_postUpdate, Program.Host.CliCopyFailed, CapacitorVersion.CurrentDisplay()) is { } target) {
            _staleDaemonNudge = new StaleDaemonNudge(target, service.Status,
                service.Snapshots.Select(snap => ((string?)snap.Daemon.Version, snap.Daemon.Pid)), restartPending.Pending,
                ProcessExecutable.Of, Program.Host.OtherInstall,
                ops.RequestRestartAsync,
                (mode, result) => LifecycleLog.Write("daemon_restart_requested", ("mode", mode), ("result", result)), _time, _shutdown.Token);
            _staleDaemonNudge.OtherInstall.Subscribe(other => {
                if (other is not null)
                    LifecycleLog.Write("daemon_on_other_install", ("version", other.Version), ("executable", other.Executable), ("copy_failure", other.CopyFailure));
                daemonOnOtherInstall.OnNext(other);
            });
        }
        if (_holdingMainWindow && _postUpdate is { } finishing) {
            ShowUpdateFinishWindow(finishing, expectedRestart.Status,
                service.Snapshots.Select(snap => ((string?)snap.Daemon.Version, (string?)snap.Daemon.Connection)),
                restartPending.Wait,
                localUpgrade is null || localStack is null || !isLocalServer || !componentsOwed
                    ? Observable.Return<LocalStepInput?>(null)
                    : localStack.WhenAnyValue(x => x.Upgrading, x => x.Headline, x => x.Detail, (upgrading, headline, detail) => (upgrading, headline, detail))
                        .CombineLatest(localUpgrade.WhenAnyValue(x => x.Outcome), localSkipped,
                            Observable.Switch(localUpgrade.WhenAnyValue(x => x.Progress).Select(p => p.Changed.Select(_ => p).StartWith(p))),
                            (banner, outcome, skipped, p) => (LocalStepInput?)new LocalStepInput(banner.upgrading, outcome, banner.headline,
                                banner.detail, skipped, p.Phase, p.From, p.To, p.DownloadFraction)),
                daemonOnOtherInstall);
        }

        if (!_shutdownStarted) {
            var notificationSettings = new NotificationSettingsService(_config.Path("notifications.json"));
            _notificationSettings = notificationSettings;
            var notificationSink = Program.Host.CreateNotificationSink(a => Dispatcher.UIThread.Post(a));
            var notificationAccess = DesktopNotifications.AccessOf(notificationSink);
            _notificationSink = notificationSink;
            _notificationAccess = notificationAccess;
            if (notificationSink is IDesktopNotificationBadge badge) {
                _notificationBadgeSubscription = new CompositeDisposable(
                    badge.BadgeCounts.Subscribe(count => _windowLifecycle?.SetPendingNotificationCount(count)),
                    WindowBase.IsActiveProperty.Changed.Where(change => change.NewValue.GetValueOrDefault())
                        .Subscribe(_ => badge.OnActivated()));
                if (desktop.Windows.Any(window => window.IsActive)) badge.OnActivated();
            }
            _notificationAccessPrompt = new DesktopNotificationAccessPrompt(
                notificationAccess, notificationSettings.Changes,
                WindowBase.IsActiveProperty.Changed.Where(change => change.NewValue.GetValueOrDefault())
                    .Select(_ => Unit.Default),
                () => !_shutdownStarted && desktop.Windows.Any(window => window.IsActive),
                RxSchedulers.MainThreadScheduler);
            _desktopNotifications = new DesktopNotificationCoordinator(
                permissions, directory, notificationSettings.Changes, _notificationSink,
                () => _shutdownStarted || desktop.Windows.Any(window => window.IsActive), _viewedAgent,
                row => {
                    if (_shutdownStarted) return;
                    _coordinator.ShowMainWindow(AppOpenEntry.Notification,
                        window => (window.DataContext as MainWindowViewModel)?.OpenSession(row.Id, row.Origin, AgentEntry.Notification));
                }, notifier, RxSchedulers.MainThreadScheduler);
            _notificationSessions = new SessionAccessLeases(
                directory.SessionAgents, sessionAccess.Acquire,
                RxSchedulers.MainThreadScheduler);
        }

        Func<SettingsTab, bool>? openSettingsOn = profiles?.Resolution is { ProfileName: { Length: > 0 } profileName, ServerUrl: { Length: > 0 } serverUrl }
            ? page => OpenSettings(desktop, new SettingsProfileStore(_config, profileName, serverUrl), service, ops, lane, notifier,
                lifecycle.PhaseClosed, lifecycle.InstallWindowsServiceAsync, lifecycleCli.ServiceStatusAsync, lifecycleCli.ServiceStatusAsync,
                page, serverLane.Status)
            : null;
        Action? openSettings = openSettingsOn is null ? null : () => _ = openSettingsOn(SettingsTab.Default);
        _openSearchSettings.OnNext(openSettingsOn is null ? null : () => _ = openSettingsOn(SettingsTab.Search));
        _openHarnessesSettings.OnNext(openSettingsOn is null ? null : () => openSettingsOn(SettingsTab.Harnesses));
        _openAboutSettings = openSettingsOn is null ? null : () => _ = openSettingsOn(SettingsTab.About);
        ConfigureSettingsMenu(openSettings);
        _appMenu.SetSetupAction(() => _ = RestartForSetupAsync(desktop));
        var os = OperatingSystem.IsMacOS() ? OSPlatform.OSX
            : OperatingSystem.IsLinux() ? OSPlatform.Linux
            : OperatingSystem.IsWindows() ? OSPlatform.Windows
            : OSPlatform.FreeBSD;
        if (UninstallRoot(os,
                () => InstallLocation.BundleRoot(Environment.ProcessPath),
                () => AppImageInstall.Detect(Environment.GetEnvironmentVariable) is null ? null
                    : AppImageInstall.StagedRoot(Environment.GetEnvironmentVariable, _userHome),
                () => Platform.Windows.VelopackInstall.Current(Environment.ProcessPath, Program.Host.CliDirectory)?.Root) is { } uninstallRoot) {
            var facts = UninstallFactsFor(uninstallRoot, service.DaemonName, profiles?.Resolution.ServerUrl, lifecycle, lifecycleProbe);
            _requestUninstall = () => _ = UninstallFromAppAsync(desktop, facts);
            _appMenu.SetUninstallAction(_requestUninstall);
        }

        // LAST, deliberately: anything above throwing lands in the catch with no
        // tray icon ever created, leaving the error window as the only surface.
        _trayVm = new TrayViewModel(
            shownService, _pause, actions, consent, openMainWindow: () => _coordinator.ShowMainWindow(AppOpenEntry.Tray),
            quit: () => desktop.TryShutdown(), openReviewPrompts: _promptCoordinator.ShowPromptWindow,
            quitAndStopDaemon: () => ShowQuitAndStopDaemon(desktop, lifecycle, quitDaemonStop),
            lifecycleAttention: lifecycleAttention, shimOfferable: shimOffer.Offerable,
            installShim: shimOffer.RunManualInstallAsync, permissions: permissions,
            remote: TrayViewModel.SummaryFrom(directory, unopenedAttention.CombineLatest(
                permissions.Pending.QueryWhenChanged(q => (IReadOnlyList<PendingPermissionRequest>)[.. q.Items])
                    .StartWith((IReadOnlyList<PendingPermissionRequest>)[]),
                PendingAttention.TraySessions)),
            updateMenu: _updates.MenuItem, updateAction: RunUpdateMenuActionAsync,
            restartPending: restartPending.Pending, openSettings: openSettings,
            finishSwitchOffered: _adoption?.FinishOffered, finishSwitch: _adoption is { } adoption ? adoption.FinishSwitchingAsync : null,
            openLaunchApprovals: launchApprovals.Show,
            toolTipHint: _closeToTrayHint is { } hint
                ? Observable.FromEvent<string?>(h => hint.TrayHintChanged += h, h => hint.TrayHintChanged -= h).StartWith(hint.TrayHint)
                : null,
            usage: _usage);
        _tray = new TrayIconManager(this, _trayVm);
        StartupMarks.Mark("tray_created", ("executable", Environment.ProcessPath));
    }

    void ShowQuitAndStopDaemon(IClassicDesktopStyleApplicationLifetime desktop, DaemonLifecycleController lifecycle, QuitDaemonStop stop) {
        if (_shutdownStarted || _uninstalling || _setupRestarting) return;
        if (_quitAndStopDaemonWindow is { } open) {
            open.Activate();
            return;
        }
        var vm = new QuitAndStopDaemonViewModel(lifecycle.Activity, () => lifecycle.ResumesAgents, stop.StopAsync, () => {
            if (!_shutdownStarted) desktop.TryShutdown();
        });
        var window = new QuitAndStopDaemonWindow { DataContext = vm };
        window.Closed += (_, _) => {
            _quitAndStopDaemonWindow = null;
            vm.Dispose();
        };
        _quitAndStopDaemonWindow = window;
        if (DialogOwner() is { } owner) window.Show(owner);
        else window.Show();
        window.Activate();
    }

    async Task SetBetaUpdatesAsync(bool enabled) {
        await _betaUpdates.SetAsync(enabled);
        if (_updates is { } updates) await updates.RecheckAsync();
    }

    internal void ConfigureSettingsMenu(Action? openSettings) => _appMenu.SetSettingsAction(openSettings);

    async Task RestartForSetupAsync(IClassicDesktopStyleApplicationLifetime desktop) {
        if (_setupRestarting || _uninstalling || _shutdownStarted) return;
        _setupRestarting = true;
        try {
            if (!await ShowLifecyclePromptDialogAsync(_coordinator?.Window,
                SetupRestartPrompt(_historyImport?.Run is { Running: true }), _shutdown.Token)) {
                _setupRestarting = false;
                return;
            }
            var start = Program.Host.NewCopy("--setup");
            desktop.Exit += (_, _) => {
                try { Process.Start(start); }
                catch (Exception ex) { Console.Error.WriteLine($"kcap: could not reopen setup: {ex.Message}"); }
            };
            desktop.TryShutdown();
        } catch (Exception ex) {
            _setupRestarting = false;
            Console.Error.WriteLine($"kcap: could not reopen setup: {ex.Message}");
            _coordinator?.Window?.Notifier?.Notify("Could not reopen setup. Please try again.");
        }
    }

    /// The root the uninstall confirmation is read against, or null where this app cannot remove itself: a macOS bundle,
    /// an AppImage's staged root (its links and CLI copy live there), or a per-user Velopack install on Windows.
    internal static string? UninstallRoot(OSPlatform os, Func<string?> macBundle, Func<string?> appImage, Func<string?> velopack) =>
        os == OSPlatform.OSX ? macBundle()
        : os == OSPlatform.Linux ? appImage()
        : os == OSPlatform.Windows ? velopack()
        : null;

    UninstallFactsSource UninstallFactsFor(string bundleRoot, string daemonName, string? profileServerUrl,
            DaemonLifecycleController? lifecycle, ILoginShellProbe probe) => new(
        LocalServerUrl: () => LocalServerFact.Read(_localRoot),
        AttachedDaemon: daemonName,
        Activity: () => lifecycle?.LatestActivity,
        LiveDaemons: () => DaemonPidLiveness.LiveDaemons(_daemonStore),
        HostedServerUrl: () => profileServerUrl is { Length: > 0 } && !IsLocalServer(profileServerUrl, _localRoot) ? profileServerUrl : null,
        TerminalPath: probe.TerminalPathAsync,
        BundleRoot: bundleRoot,
        TerminalPathTimeout: UninstallTerminalPathTimeout,
        Time: _time,
        Log: Console.Error,
        PathProfiles: () => OperatingSystem.IsMacOS()
            ? ShellProfile.Removable(_userHome, KcapLinkRemover.For(_userHome, _config, Path.Combine(bundleRoot, "Contents", "MacOS", "kcap")).Find())
            : [],
        UserPathFolder: OperatingSystem.IsWindows()
            ? () => Platform.Windows.WindowsAppRemoval.FolderOnUserPath(Path.Combine(Program.Host.CliDirectory, CliResolver.BundledCliFileName))
            : null,
        FindOtherInstalls: OperatingSystem.IsWindows() ? path => Platform.Windows.WindowsOtherKcapInstalls.Find(path, bundleRoot) : null);

    // Before the app is built nothing is attached to a daemon, so every live one is named as another's and none is
    // asked what it is doing. The profile on disk still says which server holds the sessions already sent.
    UninstallFactsSource UninstallFactsWithoutApp(string bundleRoot) => UninstallFactsFor(
        bundleRoot, "", ResolveWizardIdentity(_config, _serverEnv, _localRoot)?.Server, null, NewTerminalProbe(new ProcessRunner(_time)));

    // The same window owns preparation, removal, and the final acknowledgement.
    async Task UninstallFromAppAsync(IClassicDesktopStyleApplicationLifetime desktop, UninstallFactsSource source) {
        if (_uninstalling || _setupRestarting || _shutdownStarted) return;
        _uninstalling = true;
        var started = false;
        try {
            var request = UninstallConfirmation.Build(await source.GatherAsync(_shutdown.Token));
            var (accepted, removeSettings) = await ShowLifecycleChoiceDialogAsync(DialogOwner(), request.Prompt, _shutdown.Token);
            if (!accepted) return;
            started = StartUninstall(desktop, request.Mode(removeSettings), prepareApp: true);
            if (!started)
                _coordinator?.Window?.Notifier?.Notify("Uninstall needs the installed kcap app. Run kcap uninstall in a terminal instead.");
        } catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not start the uninstall: {ex.Message}");
            _coordinator?.Window?.Notifier?.Notify("Could not start the uninstall. Please try again.");
        } finally {
            if (!started) _uninstalling = false;
        }
    }

    // Setup and the startup screens run before the app whose teardown the menu's uninstall drives. The question is
    // asked over whatever window is up, and the removal goes to a fresh copy that starts once this one has quit.
    async Task UninstallBeforeMainAppAsync(IClassicDesktopStyleApplicationLifetime desktop) {
        if (_uninstalling || _setupRestarting || _shutdownStarted) return;
        if (Platform.Windows.VelopackInstall.Current(Environment.ProcessPath, Program.Host.CliDirectory) is not { } install) return;
        _uninstalling = true;
        var handedOver = false;
        // A start that failed has cancelled the shared token and torn the app down, and its error window is all that
        // is left. Removing the app is the likely next step from there, so the question is asked without that token,
        // once the cleanup that ends by showing that window has run.
        var failure  = _startupFailure;
        var lifetime = failure is null ? _shutdown.Token : CancellationToken.None;
        try {
            if (failure is not null) await failure.Task;
            var owner = DialogOwner() ?? desktop.Windows.FirstOrDefault(w => w.IsVisible);
            owner?.Activate();
            var facts = UninstallFactsWithoutApp(install.Root);
            var request = UninstallConfirmation.Build(await facts.GatherAsync(lifetime));
            var (accepted, removeSettings) = await ShowLifecycleChoiceDialogAsync(owner is { IsVisible: true } ? owner : null, request.Prompt, lifetime);
            if (!accepted) return;
            var start = Program.Host.NewCopy(request.Mode(removeSettings).Args());
            desktop.Exit += (_, _) => {
                try { Process.Start(start)?.Dispose(); }
                catch (Exception ex) { Console.Error.WriteLine($"kcap: could not start the uninstall: {ex.Message}"); }
            };
            handedOver = true;
            // Nothing is left for the two-pass quit to tear down after a failed start: the error window's close is
            // that state's exit.
            if (failure is null) desktop.TryShutdown();
            else if (desktop.MainWindow is { } errorWindow) errorWindow.Close();
            else desktop.Shutdown(1);
        } catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) {
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not start the uninstall: {ex.Message}");
        } finally {
            if (!handedOver) _uninstalling = false;
        }
    }

    internal static LifecyclePrompt SetupRestartPrompt(bool importRunning) => new(
        LifecyclePrompt.KindSetup, null, null, false,
        "kcap will restart to reopen setup. Your running sessions will keep going, and your settings and sign-in will stay intact."
        + (importRunning ? " Your history import will stop. Sessions already imported are kept; you can retry from setup." : ""));

    (KcapCli Cli, ILoginShellProbe Probe, ProcessRunner Runner) SettingsCli(SettingsProfileStore settings, string daemonName) {
        var runner = new ProcessRunner(_time);
        var probe = NewTerminalProbe(runner);
        var cli = new KcapCli(runner,
            CliResolver.ResolvePath(Environment.GetEnvironmentVariable, File.Exists, Program.Host.CliDirectory),
            daemonName, settings.ProfileName, probe.TerminalPathAsync,
            canonicalServer: ServerIdentity.Canonicalize(settings.ServerUrl));
        return (cli, probe, runner);
    }

    BackgroundIntelligenceSettingsViewModel NewIntelligenceSettings(
            SettingsProfileStore settings, string daemonName, LocalUpgradeController upgrade, LocalSearchController search) {
        var (cli, probe, _) = SettingsCli(settings, daemonName);
        return new BackgroundIntelligenceSettingsViewModel(cli, ct => ReadHeadlessHarnessesAsync(probe, daemonName, ct), upgrade, search, _usage);
    }

    /// The agents a daemon of this name advertises for headless prompts, else what this machine can run.
    async Task<string[]> ReadHeadlessHarnessesAsync(ILoginShellProbe probe, string daemonName, CancellationToken ct) {
        var binaries = BinaryProbe.Searching(await probe.TerminalPathAsync(ct));

        return await HeadlessHarnessSource.ReadAsync(_daemonStore, daemonName, _time,
            () => HeadlessHarnessProbe.Detect(HarnessRegistry.FromEnvironment(_userHome, binaries), binaries), ct);
    }

    HarnessesSettingsViewModel CreateHarnessesSettings(SettingsProfileStore settings, string daemonName) {
        var (cli, probe, _) = SettingsCli(settings, daemonName);
        var harnesses = HarnessRegistry.FromEnvironment(_userHome);
        var shimInstaller = CliPathInstallers.Create(probe, _userHome);
        var shimTarget = ShimTargetFor(cli.CliPath, Program.Host.CliOutlivesApp);
        return new HarnessesSettingsViewModel(settings, cli,
            HarnessesStepViewModel.BuildDetectionFeed(probe, harnesses), _shutdown.Token,
            HarnessesStepViewModel.BuildWiringCheck(probe, harnesses),
            toolsMemory: _appState,
            // The daemon's stored answer, unless a change made here just rewrote the hooks it describes.
            isUntrusted: (id, askTool) => id == HarnessId.Codex && CodexHooksUntrusted(harnesses, askTool),
            showImport: run => {
                _settingsImports.Add(run);
                (_coordinator?.Window?.DataContext as MainWindowViewModel)?.ShowHistoryImport(run);
            },
            post: action => Dispatcher.UIThread.Post(action), usage: _usage,
            grokBotFound: () => GrokBotDesktopPaths.HasChatStore(_userHome),
            grokMcpEnabled: () => Cli.Core.Harness.Grok.GrokConfigToml.HasEnabledKcapMcpServers(harnesses.Of<Cli.Core.Harness.Grok.GrokHarness>().Paths),
            ensureTerminalCommand: shimInstaller is null ? null : async ct => {
                // An inconclusive probe never offers an install, as in setup.
                if (await probe.KcapOnPathAsync(ct) != false) return null;
                // A CLI that leaves with the app (a mounted image) has nothing lasting to link.
                if (shimTarget is null)
                    return "kcap is not on your terminal PATH, and this copy cannot be linked there because it is removed when the app quits. Install kcap, then connect again.";
                var fix = new PathFixViewModel(shimInstaller, _appState, shimTarget);
                // A stop with nothing to say is still not an install, so the hooks must not go in.
                return await fix.InstallAsync(ct) ? null : fix.Message ?? "kcap could not be added to your terminal PATH. Try again.";
            });
    }

    // Runs on a pool thread: asking Codex starts its app-server, bounded by the probe's own deadline.
    bool CodexHooksUntrusted(HarnessRegistry harnesses, bool askTool) {
        var registry = AccountStore.Beside(_daemonStore).TryLoad();
        var paths    = harnesses.Of<Cli.Core.Harness.Codex.CodexHarness>().Paths;
        var trust    = askTool
            ? Cli.Core.Harness.Codex.CodexHooksTrustCheck.ReadAsync(
                  registry, paths, new Cli.Core.Harness.Codex.CodexHookTrustProbe(harnesses, _userHome, _time), _shutdown.Token)
                  .GetAwaiter().GetResult()
            : Cli.Core.Harness.Codex.CodexHooksTrustCheck.Offline(registry, paths);

        return trust == Cli.Core.Harness.Codex.CodexHooksTrust.Untrusted;
    }

    async Task<VisibilityOptionsRead?> ReadSettingsVisibilityOptionsAsync(SettingsProfileStore settings, CancellationToken ct) {
        using var timeout = new CancellationTokenSource(WizardVisibilityOptionsTimeout, _time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try {
            await Task.Run(settings.LoadProfile, bounded.Token).ConfigureAwait(false);
            if (_serverHttp?.GetRequiredService<ICapacitorHttpClient>() is not { } http) return null;
            var (client, status, _, _) = await http.ForWaitAsync(bounded.Token).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return null;
                var read = await ServerVisibilityOptions.ReadAsync(client, settings.ServerUrl, bounded.Token).ConfigureAwait(false);
                if (read.Problem is { } problem) Console.Error.WriteLine($"kcap: settings visibility options read failed: {problem}");
                return read;
            }
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            Console.Error.WriteLine($"kcap: settings visibility options read failed: {ex.Message}");
            return null;
        }
    }

    /// False when the window could not be shown.
    bool OpenSettings(IClassicDesktopStyleApplicationLifetime desktop, SettingsProfileStore settings,
            IDaemonClientService service, ILocalControlOps ops, DaemonMutationLane lane, IAppNotifier notifier, Task startupSettled,
            Func<CancellationToken, Task<MutationOutcome?>> moveToWindowsService,
            Func<CancellationToken, Task<ServiceSnapshot?>> serviceStatus,
            Func<string, CancellationToken, Task<ServiceSnapshot?>> namedServiceStatus, SettingsTab page = SettingsTab.Default,
            IObservable<ServerLaneStatus>? appLane = null) {
        if (_shutdownStarted) return false;
        if (_settingsWindow is { } open) {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.ShowPage(page);
            open.Activate();
            return true;
        }

        ProfilesSettingsViewModel profilesVm;
        SettingsViewModel         vm;
        try {
            var tokenStore = _foreignHttp.GetRequiredService<TokenStore>();
            profilesVm = new ProfilesSettingsViewModel(
                _config, tokenStore, new OnboardingGate(_config, tokenStore, _serverEnv, _localRoot, _time), settings.ProfileName,
                openSignIn: (profile, serverUrl, _) => {
                    OpenSignInDialog(profile, serverUrl, refreshAppState: profile == settings.ProfileName);
                    return Task.CompletedTask;
                },
                confirmRemove: (name, ct) => ShowLifecyclePromptDialogAsync(_settingsWindow,
                    new LifecyclePrompt(LifecyclePrompt.KindRemoveProfile, null, null, false,
                        ProfilesSettingsViewModel.RemovePrompt(name, LatestDaemonProfile(service))), ct),
                appLifetime: _shutdown.Token, appLane: appLane, daemon: service,
                switching: new ProfileSwitchServices(
                    service.DaemonName, lane.RunAsync,
                    (text, ct) => ShowLifecyclePromptDialogAsync(_settingsWindow,
                        new LifecyclePrompt(LifecyclePrompt.KindSwitchProfile, null, null, false, text), ct),
                    ct => RelaunchForSettingsAsync(desktop, _time, ct), startupSettled,
                    async (name, ct) => (await LocalControlProbe.ProbeAsync(_daemonStore, name, _time, OneShotProbeTimeout, ct)).Reachable,
                    namedServiceStatus, lane.CanRetireAsync, () => lane.RestartRequired,
                    ProfileOverridden: Environment.GetEnvironmentVariable(ProfileOverrides.ProfileVar) is { Length: > 0 },
                    PlatformSupported: AttachedIdentity.SupportsVerifiedReplace));

            vm = new SettingsViewModel(settings, service, ops,
                async (name, ct) => (await LocalControlProbe.ProbeAsync(_daemonStore, name, _time, OneShotProbeTimeout, ct)).Reachable,
                lane.RunAsync, (prompt, ct) => ShowLifecyclePromptDialogAsync(_settingsWindow, prompt, ct),
                ct => RelaunchForSettingsAsync(desktop, _time, ct), Program.Host.CanRelaunchNow, startupSettled, lane.CanRetireAsync,
                nameOverridden: Environment.GetEnvironmentVariable("KCAP_DAEMON_NAME") is { Length: > 0 },
                needsAppRestart: lane.IsRetired(service.DaemonName) || lane.RestartRequired, appLifetime: _shutdown.Token,
                notificationSettings: _notificationSettings, notificationAccess: _notificationAccess,
                profiles: profilesVm, moveToWindowsService: moveToWindowsService, serviceStatus: serviceStatus,
                harnesses: CreateHarnessesSettings(settings, service.DaemonName),
                capture: new CaptureSettingsViewModel(settings, _shutdown.Token,
                    isLocal: IsLocalServer(settings.ServerUrl, _localRoot),
                    visibilityOptions: ct => ReadSettingsVisibilityOptionsAsync(settings, ct), usage: _usage),
                localServerInstalled: () => LocalEndpoints.Read(_localRoot).Active is not null,
                usage: _usage) {
                Accounts = _accounts is { } accounts
                    ? new AccountsSettingsViewModel(accounts, lane.RunAsync, service.DaemonName, settings.ProfileName,
                        discover: () => AccountDiscovery.Find(
                            _userHome, AccountStore.Beside(_daemonStore).TryLoad() ?? new AccountRegistry(), Environment.GetEnvironmentVariable),
                        pickDirectory: PickAccountDirectoryAsync, daemonStatus: service.Status, usageClock: _usageClock, appLifetime: _shutdown.Token)
                    : null,
                Appearance = new AppearanceSettingsViewModel(_uiScale, _colorScheme, _desktopAppearance, _usage),
                Privacy    = new PrivacySettingsViewModel(_telemetry, _config, _usageNotice),
                Search     = _localStack?.Search,
                Intelligence = _localUpgrade is { } upgrade && _localSearch is { } search
                    ? NewIntelligenceSettings(settings, service.DaemonName, upgrade, search)
                    : null,
                AppExperimental = new ExperimentalSettingsViewModel(new ExperimentalSettingsStore(_config), settings.ProfileName, service,
                    ExperimentalFeatures.All.Where(f => ExperimentalSettingsStore.IsAppWide(f.Id)).ToList(),
                    saved: () => _experimentalSaved.OnNext(Unit.Default), usage: _usage),
                About = new AboutSettingsViewModel(service, SettingsCli(settings, service.DaemonName).Cli.VersionAsync, _localStack,
                    _updates?.MenuItem, _updates is not null ? RunUpdateMenuActionAsync : null,
                    followsBetas: () => _updater.AllowsPrerelease, setBetaUpdates: SetBetaUpdatesAsync, updateSettings: UpdateSettings,
                    appLifetime: _shutdown.Token, usage: _usage),
            };
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not open settings: {ex.Message}");
            notifier.Notify("Could not open settings. Try again.");
            return false;
        }

        var window = new SettingsWindow { DataContext = vm, ContentScale = _uiScale };
        _settingsWindow = window;
        window.Closing += (_, e) => { if (vm.HasActiveOperation && !_shutdownStarted) e.Cancel = true; };
        _intelligenceSettings = vm.Intelligence;
        window.Closed += (_, _) => {
            _settingsWindow = null;
            if (_intelligenceSettings == vm.Intelligence) _intelligenceSettings = null;
            vm.Dispose();
        };
        // Profiles and the saved audience are re-read whenever the window regains focus, so a `kcap use`,
        // `kcap profile add` or `kcap config set` made in a terminal shows up on return without a file watcher.
        window.Activated += (_, _) => {
            _ = profilesVm.RefreshAsync();
            _ = vm.Capture.ReloadSavedVisibilityAsync();
        };
        _ = profilesVm.RefreshAsync();
        _ = vm.About?.LoadAsync();
        window.ShowPage(page);
        _ = vm.Harnesses!.RescanAsync();
        _ = vm.Capture.RefreshVisibilityOptionsAsync();
        // Unowned, the platform would centre it on the primary monitor even when the main window is on another.
        window.PlaceOver(_coordinator?.Window ?? desktop.MainWindow);
        window.Show();
        window.Activate();
        return true;
    }

    async Task<string?> PickAccountDirectoryAsync(CancellationToken ct) {
        if (_settingsWindow?.StorageProvider is not { } storage) return null;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions {
            Title = "Choose a config directory",
            AllowMultiple = false,
        });
        ct.ThrowIfCancellationRequested();
        return folders is [{ } folder] ? folder.TryGetLocalPath() : null;
    }

    // Deferred, so each window reads the CLI version installed when it opens rather than the one
    // known at startup — the seed is what a daemon that never reported carries. The daemon version
    // is the same stripped form the status line shows, so a report and that chip cannot disagree.
    internal static IObservable<string> FeedbackTrailerFeed(
            IDaemonClientService service, string appVersion, Func<string?> cliVersion) =>
        Observable.Defer(() => service.Snapshots
            // Snapshots arrive on the daemon client's pump thread and the trailer drives a bound
            // hint. BEFORE StartWith, so the seed still arrives synchronously on subscribe — the
            // hint would otherwise render an empty trailer for a beat.
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Select(s => FeedbackTrailer.Build(appVersion, service.DaemonName,
                MainWindowViewModel.StripBuildMetadata(s.Daemon.Version), cliVersion()))
            .StartWith(FeedbackTrailer.Build(appVersion, service.DaemonName, null, cliVersion())));

    internal void OpenFeedback(IFeedbackApi api, IObservable<string> trailer, Action? signIn, FeedbackCategory category,
            string? initialMessage = null, Func<FeedbackSubmission, FeedbackMailOutcome>? mail = null) {
        if (_shutdownStarted) return;
        if (_feedbackWindow is { } open) {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            ((FeedbackViewModel)open.DataContext!).Reopen(category, initialMessage);
            return;
        }

        var vm = new FeedbackViewModel(api, category, trailer, RuntimeInformation.OSDescription,
            signIn: signIn, appLifetime: _shutdown.Token, mail: mail, initialMessage: initialMessage);

        var window = new FeedbackWindow { DataContext = vm };
        _feedbackWindow = window;
        window.Closing += (_, e) => { if (vm.IsBusy && !_shutdownStarted) e.Cancel = true; };
        window.Closed += (_, _) => { _feedbackWindow = null; vm.Dispose(); };
        window.Show();
        window.Activate();
    }

    static async Task<bool> RelaunchForSettingsAsync(
            IClassicDesktopStyleApplicationLifetime desktop, TimeProvider time, CancellationToken ct) {
        if (!await Program.Host.StartSecondCopyAsync(desktop, time, ct)) return false;
        desktop.TryShutdown();
        return true;
    }

    /// The re-auth dialog over a fresh ReauthComposition graph, pinned to one profile and server.
    /// A graph is built per open — a settled attempt's rendered state must never leak into the next
    /// sign-in. The commit checks the profile still names the server, so a row edited while the
    /// browser was open is refused rather than stamped.
    void OpenSignInDialog(string profile, string serverUrl, bool refreshAppState) {
        if (_signInWindow is { } open) {
            open.Activate();
            if (_signInGraph is { } openGraph) _ = openGraph.SignInAgainAsync(profile, serverUrl);
            return;
        }

        var graph = ReauthComposition.Build(
            _config,
            _foreignHttp.GetRequiredService<TokenStore>(),
            _foreignHttp.GetRequiredService<IHttpClientFactory>(),
            _foreignHttp.GetRequiredService<IAuthProxyClient>(),
            _foreignHttp.GetRequiredService<GitHubOAuthClient>(),
            _foreignHttp.GetRequiredService<WorkOSClient>(),
            profile, serverUrl,
            // A re-auth is not setup, so none of its sign-in reaches the setup funnel.
            WizardComposition.BuildBridges(action => Dispatcher.UIThread.Post(action), CliTelemetry.Disabled(_time), _endpoints),
            new ConsentFlipClaims(_config),
            _appState,
            new ShellUrlOpener(),
            _time,
            WizardComposition.NewOperation,
            refreshAppState,
            new CommitPrecondition.ExpectServer(serverUrl));
        var window = new SignInWindow { DataContext = graph.SignIn };

        // Hold the dialog on success so "Signed in…" is readable, refresh app state in parallel,
        // then close. Closed below is still the ONE finish path for cancel/quiesce.
        void OnSignInChanged(object? _, PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(SignInStepViewModel.Satisfied) && graph.SignIn.Satisfied)
                _ = CloseSignInAfterSuccessAsync(window, refreshAppState);
        }

        graph.SignIn.PropertyChanged += OnSignInChanged;
        window.Closed += (_, _) => {
            graph.SignIn.PropertyChanged -= OnSignInChanged;
            _signInWindow = null;
            _signInGraph  = null;
            _reauthSettle = FinishSignInAsync(graph, refreshAppState);
        };

        _signInWindow = window;
        _signInGraph  = graph;
        window.Show();
    }

    async Task CloseSignInAfterSuccessAsync(Window window, bool refreshAppState) {
        var refresh = refreshAppState ? RefreshAfterReauthAsync() : Task.CompletedTask;
        try {
            await Task.WhenAll(refresh, Task.Delay(SignInStepViewModel.SuccessHold, _time)).ConfigureAwait(true);
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: post-sign-in refresh failed: {ex.Message}");
        }

        if (ReferenceEquals(_signInWindow, window)) window.Close();
    }

    /// Clears the launcher's expired/disconnected sign-in banner path, nudges work-context
    /// refresh, and kicks attach so snapshots catch up sooner after new tokens land. The server
    /// lane's own restart is NOT awaited here — NotifySignInCompleted's subscription
    /// (BuildDaemonGraph) is the single trigger for it.
    async Task RefreshAfterReauthAsync() {
        _home?.NotifySignInCompleted();
        _serverClients?.NotifySignInCompleted();
        // Resolved afresh: the wizard may have created the profile since launch.
        if (_telemetry.Enabled || _telemetry.Paused)
            _telemetry.AddSharedProperty("logged_in",
                await TelemetryLoggedInAsync(DesktopTelemetryProfile.Resolve(_config, _serverEnv, _localRoot)).ConfigureAwait(true));
        if (_service is not null) await _service.RestartLoopAsync().ConfigureAwait(true);
    }

    Task<bool> TelemetryLoggedInAsync(DesktopTelemetryProfile profile) =>
        DesktopTelemetryLogin.LoggedInAsync(_foreignHttp.GetRequiredService<TokenStore>(), profile.ProfileName);

    /// Fire-and-forget from the dialog's Closed handler — nothing may block the UI close. The
    /// quiesce is what stops a still-running attempt from committing after the window is gone.
    async Task FinishSignInAsync(ReauthGraph graph, bool refreshAppState) {
        try {
            await graph.CloseAsync(CancellationToken.None);
            // Success path already refreshed before close; call again so a manual close after
            // Satisfied still clears the banner if the hold was interrupted.
            if (refreshAppState && graph.SignIn.Satisfied) await RefreshAfterReauthAsync();
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: sign-in dialog teardown failed: {ex.Message}");
        }
    }

    // Wizard-first mode: no service, no tray, no lifecycle controller, no
    // coordinators — just the wizard, the app-lifetime lane, and the SAME outcome consumer over a
    // wizard-local surface. Returns once the wizard has closed AND the channel has been handed on;
    // false means the lane outran the handoff cap and the graph must close its auto-actions.
    async Task<bool> RunWizardModeAsync(
            IClassicDesktopStyleApplicationLifetime desktop, DaemonMutationLane lane, OutcomeChannel channel,
            IProcessRunner runner, ILoginShellProbe probe, ProfileContext? profiles, bool alreadyAuthenticated) {
        // Setup can run for as long as the user likes, so the window after it reads the state afresh.
        _startupState = null;
        var cliPath = CliResolver.ResolvePath(Environment.GetEnvironmentVariable, File.Exists, Program.Host.CliDirectory);
        // Same rule as the shim coordinator's: only a resolved ABSOLUTE path is linkable.
        var shimTarget = ShimTargetFor(cliPath, Program.Host.CliOutlivesApp);
        var shimInstaller = CliPathInstallers.Create(probe, _userHome);
        var shimApplicable = await ResolveShimApplicableAsync(
            shimInstaller is not null, shimTarget, ct => probe.KcapOnPathAsync(ct), _shutdown.Token);
        var bridges = WizardComposition.BuildBridges(action => Dispatcher.UIThread.Post(action), _telemetry, _endpoints);
        var surface = new WizardLifecycleSurface(ConfirmLifecyclePromptAsync, action => Dispatcher.UIThread.Post(action));
        _localPrefetch ??= new LocalBundlePrefetch(() => NewWizardCli(_config, _serverEnv, _localRoot, runner, cliPath, probe), _shutdown.Token);

        var options = new WizardGraphOptions(
            _config,
            _foreignHttp.GetRequiredService<TokenStore>(),
            _foreignHttp.GetRequiredService<IHttpClientFactory>(),
            _foreignHttp.GetRequiredService<IAuthProxyClient>(),
            _foreignHttp.GetRequiredService<GitHubOAuthClient>(),
            _foreignHttp.GetRequiredService<WorkOSClient>(),
            // Nothing resolved means the gate's evaluation threw; sign-in then targets the name every
            // fallback lands on, which is what an unresolved config would have answered anyway.
            profiles?.Name ?? ProfileConfig.DefaultName,
            new ConsentFlipClaims(_config),
            bridges,
            WizardComposition.NewOperation,
            surface,
            ResolveCli: () => NewWizardCli(_config, _serverEnv, _localRoot, runner, cliPath, probe),
            ResolveOps: name => new LocalControlOps(_daemonStore, name, _time),
            ResolveIdentity: () => ResolveWizardIdentity(_config, _serverEnv, _localRoot),
            ResolveConsentFlipIdentity: () => ResolveConsentFlipIdentity(_config, _localRoot),
            RunMutation: lane.RunAsync,
            Observation: new OneShotObservation(_daemonStore, _time, OneShotProbeTimeout),
            AppState: _appState,
            ShimInstaller: shimInstaller,
            UrlOpener: new ShellUrlOpener(),
            Probe: probe,
            DetectionFeed: probe => HarnessesStepViewModel.BuildDetectionFeed(probe, HarnessRegistry.FromEnvironment(_userHome)),
            BuiltinOffer: ct => LocalBuiltinOffer.LookupAsync(_localRoot, ct),
            CliPath: cliPath,
            ShimApplicable: shimApplicable,
            ShimTarget: shimTarget,
            DefaultDaemonName: ResolveWizardIdentity(_config, _serverEnv, _localRoot)?.DaemonName,
            Time: _time,
            ShutdownToken: _shutdown.Token,
            LocalRoot: _localRoot,
            LocalEditionSupported: LocalEditionSupported,
            AlreadyAuthenticated: alreadyAuthenticated,
            ConfiguredDaemonName: () => ResolveConfiguredDaemonName(_config, _serverEnv, _localRoot),
            HeldDaemonNames: HeldDaemonNamesAsync,
            ProfileOverride: _serverEnv.Profile,
            UsageNotice: _usageNotice,
            ReportCliSetup: ReportWizardCliSetupAsync,
            ReadVisibilityOptions: ReadWizardVisibilityOptionsAsync,
            RepairClients: StaleClientRepair.ForApp(runner, probe, shimTarget, _userHome).RunAsync,
            MailSupport: report => FeedbackMail.Send(
                new FeedbackSubmission(FeedbackCategory.Bug, report, Guid.NewGuid(), FeedbackSource.Desktop),
                SystemBrowser.Instance, Clipboard.TryCopy),
            ResumeWebSignUp: WizardComposition.ResumesWebSignUp(await _appState.LoadAsync(), _time.GetUtcNow()),
            Prefetch: _localPrefetch,
            HeadlessHarnesses: (name, ct) => ReadHeadlessHarnessesAsync(probe, name, ct),
            OffersWindowsService: OperatingSystem.IsWindows());
        _localInstall ??= WizardComposition.NewInstallController(options);
        var graph = WizardComposition.BuildGraph(options with { Install = _localInstall });

        _wizardAuth = graph.Auth;
        _historyImport = graph.History;
        var window = ShowWizardWindow(desktop, graph.ViewModel, graph.Install, () => _shutdown.IsCancellationRequested, _uiScale);
        _wizardWindow = window;

        // The SAME consumer function, over the wizard's own surface: outcome presentation stays
        // single-owner while no tray or main window exists. No CLI version to disclose here —
        // wizard mode builds no lifecycle controller to have probed one.
        _ = ConsumeMutationOutcomesAsync(
            channel, surface, lane.RunAsync, probe.TerminalPathAsync, () => null, _shutdown.Token,
            WizardAttentionCopyFor);

        await WaitForWizardCloseAsync(graph.ViewModel, _shutdown.Token);
        if (graph.PathFix is { } pathFix) _wizardPathLink = pathFix.UnfinishedAsync();
        var quiesced = await HandoffAfterWizardAsync(
            graph.Auth, graph.Install, () => DaemonThenLaneQuiescedAsync(graph.Daemon, lane), QuiesceShutdownCap, channel, _time);

        _wizardAuth = null;
        if (QuitsAfterWizardClose(graph.ViewModel, windowClosed: !window.IsVisible) && !_shutdown.IsCancellationRequested)
            desktop.TryShutdown();
        // A finished onboarding leaves its window up for the main surface to take over; a window the
        // user closed is gone, and the main surface builds its own.
        if (window.IsVisible) {
            // A pending setup reopens a fresh wizard, so this one is not left beside it.
            if (_shutdown.IsCancellationRequested || LocalSetupState.Pending(_localRoot)) window.Close();
            else {
                var state = await _appState.LoadAsync();
                if (_shutdown.IsCancellationRequested) window.Close();
                else if (window.IsVisible) _adoptableWindow = (window, state);
            }
        }
        _wizardWindow = null;

        return quiesced;
    }

    // The enabler first: its name save and status reads run outside the lane, and the mutation it
    // ends in enters the lane only after them.
    static async Task DaemonThenLaneQuiescedAsync(DaemonEnabler daemon, DaemonMutationLane lane) {
        await daemon.QuiescedAsync().ConfigureAwait(false);
        await lane.QuiescedAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // Avoid a shell spawn when no PATH installer or absolute CLI path is available.
    internal static async Task<bool> ResolveShimApplicableAsync(
            bool hasInstaller, string? shimTarget, Func<CancellationToken, Task<bool?>> probeKcapOnPath, CancellationToken ct) {
        if (!hasInstaller || shimTarget is null) return false;

        return PathFixViewModel.ComputeApplicable(
            hasInstaller, shimTarget, await ProbeKcapOnPathSafelyAsync(probeKcapOnPath, ct).ConfigureAwait(true));
    }

    // A probe failure reads as unknown, never as "offer it anyway" — ComputeApplicable's own null
    // rule. A cancellation matching the caller's token is a quit, not an unknown: it propagates, so
    // no wizard window is built after the app has started shutting down (EvaluateGateSafelyAsync's rule).
    static async Task<bool?> ProbeKcapOnPathSafelyAsync(Func<CancellationToken, Task<bool?>> probe, CancellationToken ct) {
        try {
            return await probe(ct).ConfigureAwait(true);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: PATH probe failed — not offering the PATH fix: {ex.Message}");
            return null;
        }
    }

    // Rebuilt per call (LateBoundKcapCli): the wizard writes the profile, server and daemon name
    // while its steps run, so a binding pinned at composition time would query the wrong service.
    internal static IKcapCli NewWizardCli(
            ConfigRoot config, ProfileOverrides env, LocalRoot local, IProcessRunner runner, string? cliPath, ILoginShellProbe probe) {
        var identity = ResolveWizardIdentity(config, env, local);

        return new KcapCli(
            runner, cliPath, identity?.DaemonName ?? "daemon", identity?.Profile ?? ProfileConfig.DefaultName,
            probe.TerminalPathAsync, canonicalServer: identity?.Server);
    }

    // The main window, with the onboarding pane where the rail and launcher go. ShutdownMode is
    // deliberately untouched (OnExplicitShutdown, pinned in OnFrameworkInitializationCompleted):
    // closing the window never exits the app by itself; QuitsAfterWizardClose decides after the handoff.
    internal static MainWindow ShowWizardWindow(
            IClassicDesktopStyleApplicationLifetime desktop, OnboardingViewModel wizard,
            LocalInstallController? install = null, Func<bool>? shuttingDown = null, UiScaleSetting? uiScale = null) {
        var window = new MainWindow { Onboarding = wizard, ContentScale = uiScale };
        window.PlaceOnboarding();

        // Detached once the flow has closed, so the main surface's own hide-on-close is the window's
        // only close behaviour after handover.
        void OnClosing(object? sender, WindowClosingEventArgs e) {
            // Teardown settles setup itself; requesting handover here would race that cleanup.
            if (shuttingDown?.Invoke() == true) return;
            var userClose = e is { CloseReason: WindowCloseReason.WindowClosing, IsProgrammatic: false };
            if (WizardWindowClosing(wizard, install, userClose)) e.Cancel = true;
        }
        window.Closing += OnClosing;
        wizard.CloseRequested += () => window.Closing -= OnClosing;

        desktop.MainWindow = window;
        window.Show();

        return window;
    }

    /// <summary>
    /// Whether the window must stay open. A user's close during a local install interrupts it and keeps
    /// the wizard on Install, so the rollback and its settled outcome stay in view; the next close goes
    /// through. A quit is never held: the shutdown path settles the install itself.
    /// </summary>
    internal static bool WizardWindowClosing(OnboardingViewModel wizard, LocalInstallController? install, bool userClose) {
        if (userClose && install is { Running: true }) {
            install.Interrupt();
            return true;
        }

        wizard.RequestClose();
        return false;
    }

    /// Before a server is connected the main window has nothing to show, so closing setup's window quits
    /// rather than handing over; the next launch resumes setup. Read after the handoff, so a sign-in it
    /// lets commit still opens the app. The pre-flight's Quit leaves either way.
    internal static bool QuitsAfterWizardClose(OnboardingViewModel wizard, bool windowClosed) =>
        wizard.QuitRequested || (windowClosed && !wizard.Deferrable);

    // One logical close (the Done step's finish and the window's own Closing both route through
    // RequestClose, which is idempotent). Shutdown ends the wait too — a quit must never sit
    // behind a window the user is no longer looking at.
    internal static async Task WaitForWizardCloseAsync(OnboardingViewModel wizard, CancellationToken ct) {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnCloseRequested() => closed.TrySetResult();

        wizard.CloseRequested += OnCloseRequested;
        if (wizard.Closed) closed.TrySetResult();
        await using var registration = ct.Register(() => closed.TrySetResult());
        try {
            await closed.Task.ConfigureAwait(true);
        } finally {
            wizard.CloseRequested -= OnCloseRequested;
        }
    }

    /// <summary>Close boundary: settle the local install and sign-in, quiesce the lane under the cap,
    /// then transfer the channel. A history import keeps running into the main window.</summary>
    internal static async Task<bool> HandoffAfterWizardAsync(
            WizardAuthService? auth, LocalInstallController? install, Func<Task> laneQuiescedAsync, TimeSpan cap,
            OutcomeChannel channel, TimeProvider time) {
        if (install is not null) await install.SettleAsync().ConfigureAwait(false);
        await CancelAndAwaitAuthAsync(auth).ConfigureAwait(false);
        var quiesced = await AwaitQuiescedAsync(laneQuiescedAsync, cap, time).ConfigureAwait(false);
        channel.TransferConsumer();

        return quiesced;
    }

    // AuthAttempt.Result never faults (an operation that throws arrives as Failed), so this is a
    // pattern-match, not a try/catch: only a failure has anything left to say at this point.
    internal static async Task<AuthResult?> CancelAndAwaitAuthAsync(WizardAuthService? auth) {
        if (auth?.Current is not { } attempt) return null;

        attempt.Cancel();
        var result = await attempt.Result.ConfigureAwait(false);

        switch (result) {
            case AuthResult.Failed failed:
                Console.Error.WriteLine($"kcap: onboarding sign-in ended with a failure: {failed.Message}");
                break;
            case AuthResult.Committed or AuthResult.Cancelled or AuthResult.Retarget:
                // Committed is already durable and the fresh resolution below reads it; the other
                // two wrote nothing. Nothing to surface either way.
                break;
        }

        return result;
    }

    // The error window shuts down directly, bypassing normal teardown, so all live services
    // and windows must be released before showing it.
    internal static async Task HandleStartupFailureAsync(
            IClassicDesktopStyleApplicationLifetime desktop, Exception ex, DaemonClientService? service,
            CancellationTokenSource shutdown, IReadOnlyList<IDisposable?> uiDisposables,
            DaemonLifecycleController? lifecycle = null, DaemonMutationLane? lane = null, LocalUpgradeController? upgrade = null,
            LocalSearchController? search = null, AppMenuBar? menuBar = null, MainWindowCoordinator? coordinator = null) {
        menuBar?.SetLaunchApprovalsAction(null);
        coordinator?.QuitInProgress = true;
        shutdown.Cancel();
        desktop.MainWindow?.Close();
        desktop.MainWindow = null;

        // The dependent goes first (it subscribes to service's streams) — same ordering rule as
        // the normal shutdown path below. Its own DisposeAsync cancels its independent lifetime
        // token and waits out any mutation it started; that wait is unbounded here on purpose — a
        // startup failure has no live UI to defer against, so there is nothing to keep responsive.
        if (lifecycle is not null) {
            try {
                await lifecycle.DisposeAsync();
            } catch (Exception disposeEx) {
                Console.Error.WriteLine($"kcap app failed to dispose the daemon lifecycle controller during startup-failure cleanup: {disposeEx}");
            }
        }
        if (service is not null) {
            try {
                await service.DisposeAsync();
            } catch (Exception disposeEx) {
                Console.Error.WriteLine($"kcap app failed to dispose the daemon client service during startup-failure cleanup: {disposeEx}");
            }
        }
        // The lane goes LAST: both lifecycle and service can still be calling its RunAsync until their own disposal above completes.
        if (lane is not null) {
            try {
                await lane.DisposeAsync();
            } catch (Exception disposeEx) {
                Console.Error.WriteLine($"kcap app failed to dispose the daemon mutation lane during startup-failure cleanup: {disposeEx}");
            }
        }
        // The error window's close shuts down directly, so a running upgrade settles here or not at
        // all; the cancel first keeps one whose journal read is still in flight from spawning.
        if (upgrade is not null) {
            shutdown.Cancel();
            await upgrade.SettleAsync();
        }
        if (search is not null) {
            shutdown.Cancel();
            await search.SettleAsync();
        }
        // Same rule, same reason, for whatever the success path had already built when it threw
        // (tray icon first): the error window's close handler force-shuts-down, so this is their
        // only cleanup too. Entries are null when that step was never reached.
        DisposeAll(uiDisposables, "startup-failure cleanup");
        ShowStartupError(desktop, ex);
    }

    // Split out of the catch so a test can drive it against a fake
    // IClassicDesktopStyleApplicationLifetime (no real windowing/desktop lifetime needed) and
    // assert the ShutdownMode pin, the MainWindow assignment, and the deferred Shutdown(1) all
    // happen in the right order.
    internal static void ShowStartupError(IClassicDesktopStyleApplicationLifetime desktop, Exception ex) {
        // Also pinned app-wide, but this path's exit code depends on it: under OnLastWindowClose the
        // CLR Closed handler's Shutdown(1) runs before the routed WindowClosedEvent, whose
        // TryShutdown() then overwrites the exit code with 0.
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Showing a window is legal before Avalonia's main loop starts (StartWithClassicDesktopLifetime
        // does the same); calling desktop.Shutdown(1) directly throws when startup faulted
        // synchronously, before the main loop began.
        var errorWindow = BuildStartupErrorWindow(ex, Program.StartupCrashLogPath);
        if (desktop.MainWindow is null) desktop.MainWindow = errorWindow;
        errorWindow.Closed += (_, _) => desktop.Shutdown(1);
        errorWindow.Show();
    }

    /// The app theme's brush, or null before the theme has loaded, which leaves the default.
    static IBrush? KcapBrush(string key) =>
        Current?.TryGetResource(key, null, out var brush) == true ? brush as IBrush : null;

    internal static Window BuildStartupErrorWindow(Exception ex, string? crashLogPath = null) =>
        new() {
            Title = "kcap — startup failed",
            Icon = ProductIcon.WindowIcon,
            Width = 640,
            Height = 400,
            Background = KcapBrush("KcapCanvasBrush"),
            Foreground = KcapBrush("KcapTextBrush"),
            Content = new ScrollViewer {
                Content = new SelectableTextBlock {
                    Text = ex switch {
                        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException =>
                            "kcap couldn’t load a required component. Update or reinstall kcap, then open it again.",
                        UnauthorizedAccessException =>
                            "kcap couldn’t access files it needs to start. Check your permissions, then open kcap again.",
                        _ when crashLogPath is not null =>
                            $"kcap couldn’t start. Close this window and open kcap again. If it keeps happening, look for the crash log at {crashLogPath} and contact support.",
                        _ => "kcap couldn’t start. Close this window and open kcap again. Contact support if it keeps happening.",
                    },
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

    // The MainWindowCoordinator's window factory, split out of StartAsync so a test can drive
    // "build VM+window, assign, and Show()" against a fake service without needing a real
    // daemon/profile. It must call Show() itself: StartWithClassicDesktopLifetime calls
    // ShowMainWindow() exactly once, right after Start, while desktop.MainWindow is still null
    // because startup awaits (the gate's config read, and in wizard-first mode the whole wizard).
    // Show() on an already-visible window is a no-op.
    /// The profile the attached daemon reports, or null when no daemon is attached now or it does not
    /// say. Both streams replay their latest value on subscribe, and a snapshot outlives a detach.
    static string? LatestDaemonProfile(IDaemonClientService service) {
        string? profile = null;
        var attached = false;
        using (service.Status.Subscribe(s => attached = s.State == AttachState.Connected)) { }
        using (service.Snapshots.Subscribe(s => profile = s.Daemon.Profile)) { }
        return attached ? profile : null;
    }

    internal static MainWindow BuildAndShowMainWindow(
            IDaemonClientService service, ConfigRoot config, IAppStateStore appState,
            AgentActionService actions, IAppNotifier notifier, ITicker ticker,
            CancellationToken shutdownToken, ActivityViewModel activity, ILaunchClient launch,
            TimeProvider time,
            Func<CancellationToken, Task>? startAction = null,
            IObservable<string?>? lifecycleStatus = null,
            NavigationGate? navigation = null, Action<Func<Task>>? trackWorkspaceTeardown = null,
            Func<string, WorkspaceViewModel>? workspaceFactory = null, string? tenantName = null,
            IObservable<IReadOnlySet<string>>? agentsWithPending = null,
            IObservable<IReadOnlySet<string>>? agentsAwaitingAnswer = null, Action? requestSignIn = null,
            IObservable<string?>? lifecycleAttention = null, IObservable<string?>? identityReport = null,
            IObservable<IReadOnlyDictionary<string, RunningWork>>? agentsRunningWork = null,
            IObservable<IReadOnlyDictionary<string, RailPullRequestSummary>>? pullRequestSummaries = null,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>>? wakeUps = null,
            IObserver<Func<AgentRow, bool>>? railShown = null, GitHubLinkStatuses? githubLinks = null,
            IAgentDirectory? directory = null, IRemoteAgentsService? remoteAgents = null,
            IServerLane? lane = null, IObservable<AccountsSnapshotDto?>? localAccounts = null,
            Func<CancellationToken, Task<string?>>? viewerId = null,
            Func<string?>? localMachineId = null, IObservable<DaemonRestartWait>? restartPending = null,
            IObservable<DaemonOnOtherInstall?>? daemonOnOtherInstall = null,
            Func<string, AgentOrigin?>? originOf = null,
            Func<string, RemoteSessionViewModel?>? remoteWorkspaceFactory = null,
            IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>? modelCatalog = null,
            IAttachmentUploader? uploader = null, string? appServerUrl = null,
            Action<FeedbackCategory, string?>? openFeedback = null, IObservable<Action?>? settingsAction = null,
            (MainWindow Window, AppState State)? adopt = null, AppState? state = null, bool show = true,
            Action? requestSetup = null, HistoryImportRun? historyImport = null,
            IObservable<bool>? backgroundPriority = null, IObservable<ReloadState?>? reloadState = null,
            IObservable<bool>? isReloading = null, Func<CancellationToken, Task>? reloadDaemon = null,
            IObservable<bool>? movingToWindowsService = null,
            LocalServerRecoveryViewModel? localServer = null, LocalStackViewModel? localStack = null,
            UiScaleSetting? uiScale = null, UsageDataNotice? usageNotice = null,
            WebWorkspaceViewModel? web = null, Action? openLaunchApprovals = null,
            Func<string, RemoteSessionViewModel?>? serverWorkspaceFactory = null, IServerSessionsService? sessions = null,
            RailPreferencesStore? railPreferences = null, AccountReadings? readings = null,
            Func<CancellationToken, Task>? repairDaemon = null, IObservable<DaemonRepairOffer?>? repairOffer = null,
            string? profileName = null, Func<SearchRequest, CancellationToken, Task<SearchFetch>>? search = null,
            IObservable<Func<bool>?>? harnessesSettingsAction = null, IObservable<NewHarnesses?>? newHarnesses = null, INextWorkApi? nextWork = null, Action<string>? openUrl = null,
            ComposerPickers? pickers = null,
            IKcapCli? sessionCli = null,
            Func<bool>? nextWorkEnabled = null,
            Func<bool>? simplifiedSidebarEnabled = null,
            IInboxApi? inbox = null,
            IObservable<Unit>? inboxSignInCompleted = null,
            IObservable<SessionModelCatalog>? sessionModels = null,
            IObservable<Unit>? nextWorkSwitchMayChange = null,
            Func<CancellationToken, Task<IReadOnlyList<RailProject>?>>? readProjects = null,
            Func<string, CancellationToken, Task<RailWorkItems?>>? readWorkItems = null,
            IWorkItemPageApi? workItemPages = null, IPageContentSource? pageContent = null, IWebViewAvailability? webView = null,
            Func<AgentRow, string, CancellationToken, Task<SessionRenameResult>>? renameSession = null,
            Func<AgentRow, bool>? canRenameSession = null, WorkItemMainSessions? mainSessions = null, DesktopUsage? usage = null) {
        // Notifier is set on the WINDOW (the toast overlay), not the ViewModel — the toast
        // is a View-level concern (WindowNotificationManager lives on MainWindow) independent of
        // the VM's WhenActivated-scoped projections.
        //
        // Home is built here, over the SAME `service` instance MainWindowViewModel itself uses —
        // never a second daemon connection. The composition root passes its held server lane so
        // teardown can dispose it; a caller building its own graph (a test) passes a stub.
        //
        // Home's three navigation callbacks close over `vm`, which cannot exist yet (it takes Home
        // itself) — a captured local, assigned right below, is what ties the knot without a
        // settable hook on either ViewModel. Every callback runs on the UI thread, after both
        // objects exist.

        // A caller with no live remote lane (most existing tests) falls back to the local-only
        // stand-in — NoRemoteAgents/NoServerLane never report a remote agent, so the directory
        // just mirrors `service`. The composition root always supplies its own `directory`.
        var resolvedDirectory = directory ?? new AgentDirectory(
            service, remoteAgents ?? new NoRemoteAgents(), lane ?? new NoServerLane(), new RepoIdentityResolver(),
            GitRepository.ResolveMainRepoRoot, localMachineId, appServerUrl: null, time);

        readings ??= new AccountReadings(
            localAccounts ?? Observable.Return<AccountsSnapshotDto?>(null),
            remoteAgents?.DrawableDaemonAccounts ?? Observable.Return<IReadOnlyList<DaemonAccountsDto>>([]),
            UsageClock.Create(time));

        MainWindowViewModel? vm = null;
        HomeViewModel? homeRef = null;
        var knownRepos = new RepoPathStore(config, time).GetSortedPathsAsync;
        var enabled = nextWorkEnabled ?? (() => false);
        var checkouts = new LocalRepoCheckouts(knownRepos);
        var nextWorkBand = nextWork is null ? null : new NextWorkBandViewModel(
            nextWork, time, appServerUrl is { Length: > 0 } ? new NextWorkSeenStore(appState, appServerUrl) : null,
            openUrl: openUrl, openSession: sessionId => vm?.OpenSession(sessionId, AgentOrigin.Server), notify: notifier.Notify,
            launched: _ => notifier.Notify("Agent starting. It shows in the sidebar once its daemon picks it up."),
            localDaemon: service.DaemonName, enabled: enabled,
            fill: fill => homeRef?.FillFromNextWorkAsync(fill) ?? Task.CompletedTask,
            localCheckout: checkouts.FindAsync, preferredVendor: () => homeRef?.SelectedVendor);
        // Connecting is when the snapshot first becomes readable; the interval keeps an idle launcher current, as a
        // web Home tab is kept current by its live nudges. The switch is re-read when Settings saves and whenever a
        // window gains focus, which is how a `kcap experimental` run in a terminal shows up without a file watcher.
        nextWorkBand?.WatchRefreshes(Observable.Merge(
                (lane?.Status ?? Observable.Never<ServerLaneStatus>()).Select(s => s.State).DistinctUntilChanged()
                    .Where(s => s == ServerLaneState.Connected).Select(_ => Unit.Default),
                Observable.Interval(TimeSpan.FromMinutes(2)).Select(_ => Unit.Default),
                ExperimentalSwitch.Flips(enabled, () => nextWorkBand.SwitchShown, nextWorkSwitchMayChange ?? Observable.Never<Unit>(),
                    TaskPoolScheduler.Default))
            .ObserveOn(RxSchedulers.MainThreadScheduler));
        var home = new HomeViewModel(
            service, appState,
            launch, knownRepos, time, shutdownToken,
            navigationGeneration: () => vm?.NavigationGeneration ?? 0,
            openSessionIfCurrent: (agentId, origin, generation) => vm?.OpenSessionIfCurrent(agentId, origin, generation),
            requestSignIn: requestSignIn,
            daemons: remoteAgents?.Daemons, viewerId: viewerId, laneStatus: lane?.Status,
            localMachineId: localMachineId, launchFailures: lane?.LaunchFailures, directory: resolvedDirectory,
            modelCatalog: modelCatalog, uploader: uploader, appServerUrl: appServerUrl,
            listing: remoteAgents?.Listing, daemonAccounts: remoteAgents?.DaemonAccounts, localAccounts: localAccounts,
            retryListing: remoteAgents is null ? null : remoteAgents.RefreshDaemonsAsync, readings: readings,
            branches: new GitBranchReader(new ProcessRunner(time), time),
            pickers: pickers,
            launchFailed: agentId => vm?.CloseFailedLaunch(agentId),
            openFeedback: openFeedback, launchFailureDetails: lane is null ? null : lane.GetLaunchFailureDetailsAsync) {
                LocalStack = localStack, UsageNotice = usageNotice, NextWork = nextWorkBand,
                OpenFolderPrivacySettings = OperatingSystem.IsMacOS() ? () => MacPrivacySettings.OpenFilesAndFolders(new ShellUrlOpener()) : null,
            };
        homeRef = home;
        if (localServer is not null) home.AttachLocalServerRecovery(localServer);
        if (lane is ServerConnectionService serverLane) home.AttachServerRetry(() => serverLane.RestartAsync());
        if (repairDaemon is not null && repairOffer is not null) home.AttachServiceRepair(repairDaemon, repairOffer, shutdownToken);
        if (harnessesSettingsAction is not null) home.AttachHarnessesSettings(harnessesSettingsAction);
        if (newHarnesses is not null) home.AttachNewHarnesses(newHarnesses);
        // Same knot as home above, over the SAME `service` instance — its callbacks close over
        // `vm`, not a local, so no two-step forward-declaration is needed.
        // Both rail actions route through the one call, each naming the lane of the row that was
        // clicked: an unproven twin pair keeps a row on each lane under the same id, and the VM's
        // own lookup would open the local one for both.
        // One read for the rail and the window placement below, before the rail exists, so it opens in
        // the shape of the user this profile last resolved to; the lane's own answer rebinds it below.
        var savedState = adopt?.State ?? state ?? appState.LoadAsync().GetAwaiter().GetResult();
        RailPreferences? initialRail = null;
        string? railUser = null;
        Func<string, Task<RailPreferences>>? bindRailUser = null;
        Action<RailPreferences>? persistRail = null;
        if (railPreferences is { } prefs && appServerUrl is { Length: > 0 } url && profileName is { Length: > 0 } name) {
            (initialRail, railUser) = RailPreferencesStore.Opening(savedState, url, name);
            bindRailUser = async userId => {
                railUser = userId;
                return await prefs.BindUserAsync(url, name, userId).ConfigureAwait(false);
            };
            persistRail = set => { if (railUser is { } userId) _ = prefs.SaveAsync(url, userId, set); };
        }
        MainWindow? railOwner = null;
        var railActions = sessionCli is null ? null : new RailSessionActions(
            rename: (agentId, origin) => vm?.RenameSession(agentId, origin),
            hide: sessionCli.HideSessionAsync, disable: sessionCli.DisableSessionAsync,
            confirmDelete: label => Dispatcher.UIThread.InvokeAsync(() => ShowConfirmDeleteSessionAsync(railOwner, label)),
            stop: (agentId, label, kind, origin) => actions.RequestStop(agentId, label, kind, origin),
            notifier: notifier, refresh: sessions is null ? null : sessions.ReconcileAsync, shutdown: shutdownToken);
        var rail = new SessionRailViewModel(
            resolvedDirectory, openLocalSession: agentId => vm?.OpenSession(agentId, AgentOrigin.Local, AgentEntry.Rail),
            openRemoteSession: agentId => vm?.OpenSession(agentId, AgentOrigin.Remote, AgentEntry.Rail), time: time, agentsWithPending: agentsWithPending,
            agentsAwaitingAnswer: agentsAwaitingAnswer, agentsRunningWork: agentsRunningWork,
            pullRequests: pullRequestSummaries, openPullRequest: (agentId, origin, subject) => vm?.OpenSessionPullRequest(agentId, origin, subject),
            openServerSession: sessionId => vm?.OpenSession(sessionId, AgentOrigin.Server, AgentEntry.Rail),
            sessions: sessions, preferences: initialRail, persistPreferences: persistRail,
            scopeLocked: localServer?.IsLocalServer == true, shownRows: railShown, sessionActions: railActions,
            models: sessionModels, wakeUps: wakeUps, bindUserPreferences: bindRailUser,
            // Distinct before the filter: a reconnect or sign-in clears the viewer first, so the same viewer reads again.
            projects: sessions is null || readProjects is null ? null : Observable.Switch(sessions.ViewerUserId
                    .DistinctUntilChanged()
                    .Where(id => id is { Length: > 0 })
                    .Select(_ => Observable.FromAsync(readProjects).Catch(Observable.Empty<IReadOnlyList<RailProject>?>())))
                .Where(list => list is not null)
                .Select(list => list!),
            readWorkItems: sessions is null ? null : readWorkItems,
            // A person's change moves the work item its session arrives with, so the listing is read again.
            workItemsChanged: sessions?.Snapshots.Select(_ => Unit.Default)
                .Merge((workItemPages?.Changed ?? Observable.Never<Unit>()).Do(changed => { _ = sessions.ReconcileAsync(); })),
            suggestedSessions: workItemPages?.SuggestedSessions,
            stopSession: actions.RequestStop,
            closeWorkspace: () => vm?.CloseWorkspace(),
            fileSession: workItemPages is null ? null : (workItemId, sessionId) => workItemPages.MoveSessionAsync(workItemId, sessionId, CancellationToken.None),
            unfileSession: workItemPages is null ? null : (workItemId, sessionId) => workItemPages.RemoveSessionAsync(workItemId, sessionId, CancellationToken.None),
            notifier: notifier, renameSession: renameSession, canRenameSession: canRenameSession,
            renameWorkItem: workItemPages is null ? null : (workItemId, title) => workItemPages.RenameAsync(workItemId, title, CancellationToken.None),
            createWorkItem: workItemPages is null ? null : (sessionId, title) => workItemPages.CreateForSessionAsync(sessionId, title, CancellationToken.None),
            openWorkItem: workItemPages is null ? null : id => vm?.OpenWorkItemCommand.Execute(id).Subscribe(),
            createProjectWorkItem: workItemPages is null ? null : async (projectId, title, workingDirectory) => {
                var created = await workItemPages.CreateAsync(projectId, title, CancellationToken.None);
                if (created is not null && workingDirectory is not null) await home.SelectLocalRepositoryAsync(workingDirectory);
                return created;
            });
        home.AttachWorkItems(rail.ProjectWorkItems.Select(next => next.Read?.Items ?? []));
        home.AttachProject(rail.WhenAnyValue(r => r.Project).Select(project => project?.Id));
        // The page mutates on whatever thread its inputs arrive on, so every input lands on the UI thread.
        Func<Func<string, PinPresentation, CancellationToken, Task<SearchOpenOutcome>>, SessionSearchViewModel>? searchFactory =
            search is null || sessions is null ? null : open => new SessionSearchViewModel(
                search,
                sessions.Identity.ObserveOn(RxSchedulers.MainThreadScheduler),
                (lane?.SessionAccessChanged ?? Observable.Never<string>()).ObserveOn(RxSchedulers.MainThreadScheduler),
                time, RxSchedulers.MainThreadScheduler, open, sidebar: () => rail.Groups.SelectMany(group => group.Sessions),
                openSidebar: row => vm?.OpenSession(row.Id, row.IsServer ? AgentOrigin.Server : row.IsRemote ? AgentOrigin.Remote : AgentOrigin.Local,
                    AgentEntry.Search) == true,
                viewerUserId: sessions.ViewerUserId.ObserveOn(RxSchedulers.MainThreadScheduler));
        var flippedOnWorkItemPages = new HashSet<string>(StringComparer.Ordinal);
        Func<PageKey, IPage?>? pages = sessions is null ? null : key => key switch {
            PageKey.WorkItem { Id: var id } when workItemPages is not null => new WorkItemPageViewModel(
                id, workItemPages, resolvedDirectory, time, flippedOnWorkItemPages,
                needsYou: (agentsWithPending ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty))
                    .CombineLatest(agentsAwaitingAnswer ?? Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty),
                        (permissions, answers) => (IReadOnlySet<string>)permissions.Union(answers).ToFrozenSet(StringComparer.Ordinal)),
                changed: sessions.Snapshots.Select(_ => Unit.Default).Merge(workItemPages.Changed),
                openSession: sessionId => _ = vm?.OpenPageSessionAsync(sessionId),
                openUrl: openUrl,
                viewPage: pageContent is null || webView is null ? null : (pageId, url) => webView.IsAvailable
                    ? new PageViewerViewModel(pageContent, pageId, url, new ShellUrlOpener(), time, webViewAvailable: true) : null,
                launcher: home),
            PageKey.SessionsKey => new SessionsPageViewModel(
                sessions, rail.WhenAnyValue(r => r.Scope, r => r.Project, (scope, project) => (scope, project)), time,
                openSession: sessionId => _ = vm?.OpenPageSessionAsync(sessionId)),
            PageKey.WorkItemsKey when readWorkItems is not null => new WorkItemsPageViewModel(
                rail.ProjectWorkItems, rail.WhenAnyValue(r => r.Scope), sessions.ViewerIds, openWorkItem: id => vm?.OpenWorkItemCommand.Execute(id).Subscribe()),
            _ => null,
        };
        InboxSettingsWindow? inboxSettings = null;
        InboxBellViewModel? inboxBell = null;
        if (inbox is not null && lane is not null) {
            var inboxChanged = lane.NotificationsChanged;
            inboxBell = new InboxBellViewModel(inbox, lane.Status, inboxChanged, url => openUrl?.Invoke(url), () => {
                if (inboxSettings is { } shown) {
                    shown.Activate();
                    return;
                }
                var settingsVm = new InboxSettingsViewModel(inbox, inboxChanged, inboxBell?.PassesOffered == true,
                    () => { if (appServerUrl is { Length: > 0 }) openUrl?.Invoke(appServerUrl); });
                var settingsWindow = new InboxSettingsWindow { DataContext = settingsVm };
                inboxSettings = settingsWindow;
                settingsWindow.Closed += (_, _) => { inboxSettings = null; settingsVm.Dispose(); };
                if (railOwner is not null) settingsWindow.Show(railOwner);
                else settingsWindow.Show();
            }, time, inboxSignInCompleted);
            // One settings window serves one account; reopening it reads the account signed in now.
            inboxBell.AccountChanged += () => inboxSettings?.Close();
        }
        vm = new MainWindowViewModel(
            service, shutdownToken, activity, time, startAction, lifecycleStatus, home: home,
            navigation: navigation, trackWorkspaceTeardown: trackWorkspaceTeardown, workspaceFactory: workspaceFactory,
            rail: rail, tenantName: tenantName, lifecycleAttention: lifecycleAttention, identityReport: identityReport,
            laneStatus: lane?.Status, restartPending: restartPending, daemonOnOtherInstall: daemonOnOtherInstall,
            originOf: originOf, remoteWorkspaceFactory: remoteWorkspaceFactory, directory: resolvedDirectory,
            serverWorkspaceFactory: serverWorkspaceFactory, sessions: sessions,
            searchFactory: searchFactory, appServerUrl: appServerUrl, pages: pages, mainSessions: mainSessions,
            openFeedback: openFeedback is null ? null : category => openFeedback(category, null), opener: new ShellUrlOpener(), requestSignIn: requestSignIn,
            settingsAction: settingsAction, requestSetup: requestSetup, historyImport: historyImport,
            backgroundPriority: backgroundPriority, reloadState: reloadState, isReloading: isReloading, reloadDaemon: reloadDaemon, openLaunchApprovals: openLaunchApprovals,
            movingToWindowsService: movingToWindowsService, usage: usage) {
            LocalStack = localStack,
            Web = web,
            Inbox = inboxBell,
            SimplifiedRail = simplifiedSidebarEnabled?.Invoke() == true,
        };
        var window = adopt?.Window ?? new MainWindow();
        railOwner = window;
        window.DataContext = vm;
        if (simplifiedSidebarEnabled is not null && nextWorkSwitchMayChange is not null) {
            // Every read is applied, in order: filtering against the applied value drops a read made while an
            // earlier one is still queued for the UI thread, and the rail then disagrees with the saved setting.
            var railSwitchWatch = nextWorkSwitchMayChange
                .ObserveOn(TaskPoolScheduler.Default)
                .Select(_ => simplifiedSidebarEnabled())
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(on => vm.SimplifiedRail = on);
            window.Closed += (_, _) => railSwitchWatch.Dispose();
        }
        window.Closed += (_, _) => {
            vm.Search?.Dispose();
            vm.Page?.Dispose();
            inboxSettings?.Close();
            inboxBell?.Dispose();
        };
        // An adopted window still holds the labels over the directory it was built with.
        window.GetValue(MarkdownView.AgentLinksProperty)?.Dispose();
        var agentLinks = new AgentLinkLabels(appServerUrl, resolvedDirectory.Rows, RxSchedulers.MainThreadScheduler);
        MarkdownView.SetAgentLinks(window, agentLinks);
        window.Closed += (_, _) => agentLinks.Dispose();
        MarkdownView.SetGitHubLinks(window, githubLinks);
        window.Notifier = notifier;
        window.ContentScale = uiScale;
        window.Onboarding = null;
        WindowSizeMemory.Apply(window, savedState);
        WindowSizeMemory.Attach(window, appState);
        PaneLayoutMemory.Apply(window.Panes, savedState);
        PaneLayoutMemory.Attach(window.Panes, appState);
        if (show) window.Show();
        return window;
    }

    // Only the first main window: a later rebuild is not start-up.
    MainWindow TrackStartupMarks(Func<MainWindow> build) {
        var started = _time.GetTimestamp();
        var window = build();
        if (_windowBuild is not null) return window;
        _windowBuild = _time.GetElapsedTime(started);

        // A window held behind an update's progress is hidden again before it renders; its mark waits for the real show.
        RenderedFrame.WhenDrawn(window, () => true, _time, at => _ = Task.Run(() => StartupMarks.Mark("window_shown", at)));
        window.SessionRail.OnFirstSessionsPainted(_time, at => {
            _ = Task.Run(() => StartupMarks.Mark("first_sessions_painted", at));
            _chatWarmup?.RowsPainted(window);
        });
        return window;
    }

    /// Publishes the directory row key of the agent open in the main window while that window is active.
    MainWindow TrackViewedAgent(MainWindow window) {
        if (window.DataContext is not MainWindowViewModel vm) return window;
        var subscription = window.GetObservable(WindowBase.IsActiveProperty)
            .CombineLatest(vm.WhenAnyValue(x => x.CurrentWorkspace), (active, open) => !active ? null : open switch {
                RemoteSessionViewModel { IsSessionOnly: true } session => $"server:{session.AgentId}",
                RemoteSessionViewModel remote => $"remote:{remote.AgentId}",
                { } local => $"local:{local.AgentId}",
                null => null,
            })
            .DistinctUntilChanged()
            .Subscribe(_viewedAgent.OnNext);
        var open = vm.OpenSessionId
            .Select(id => id is { Length: > 0 } ? (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal) { id } : FrozenSet<string>.Empty)
            .Subscribe(_openSessions.OnNext);
        window.Closed += (_, _) => {
            subscription.Dispose();
            open.Dispose();
            _openSessions.OnNext(FrozenSet<string>.Empty);
        };
        return window;
    }

    // Wires the CLI facade over the lane's PATH probe (a broken override is "no CLI"); also builds the shim/consent-flip coordinators, sharing rather than re-resolving them.
    (DaemonLifecycleController Lifecycle, ShimOfferCoordinator ShimOffer, ConsentFlipCoordinator ConsentFlip,
            ILifecycleSurface Surface, ILoginShellProbe Probe, IKcapCli Cli) BuildLifecycleController(
            DaemonClientService service, ILocalControlOps ops, bool autoActionsPermanentlyClosed,
            Action<string> setLifecycleStatus, Action<string> setLifecycleAttention, Action<string> withdrawLifecycleAttention,
            Func<MutationRequest, CancellationToken, Task<MutationOutcome>> runMutation,
            ResolvedProfile? profile, Func<bool> requiresAppRestart,
            Func<MutationRequest, CancellationToken, Task<string?>> replacementCliVersion, ILoginShellProbe probe) {
        var cliPath = CliResolver.ResolvePath(Environment.GetEnvironmentVariable, File.Exists, Program.Host.CliDirectory);
        var runner  = new ProcessRunner(_time);
        var canonicalServer = ServerIdentity.Canonicalize(profile?.ServerUrl);
        // Shared with the lane's probe (not re-resolved) — the PATH overlay on `install`
        // must reflect the SAME probe outcome that the controller's preconditions/PathDegraded see.
        var cli     = new KcapCli(runner, cliPath, service.DaemonName, profile?.ProfileName ?? "default", probe.TerminalPathAsync,
            canonicalServer: canonicalServer);
        var surface = new LifecycleSurface(setLifecycleStatus, setLifecycleAttention, ConfirmLifecyclePromptAsync, withdrawLifecycleAttention);
        _lifecycleSurface = surface;

        var lifecycle = new DaemonLifecycleController(
            service, cli, probe, surface, () => Task.FromResult(ValidProfileName(profile)), _time,
            canonicalServer, runMutation, autoActionsPermanentlyClosed, requiresAppRestart,
            replacementCliVersion: replacementCliVersion);

        // The shim links to the RESOLVED ABSOLUTE path only — CliResolver's bare "kcap" PATH
        // fallback means there is nothing to link, so the offer and the menu item both stay off
        // for the whole run.
        var shimTarget = ShimTargetFor(cliPath, Program.Host.CliOutlivesApp);
        // autoOfferSuppressed: Start() always runs — Offerable/manual install must keep working in Incomplete mode; only the once-ever auto-offer dialog is skipped.
        var shimOffer = new ShimOfferCoordinator(
            Task.WhenAll(lifecycle.PhaseClosed, _updateHandedOver.Task, _adoption?.FirstLook ?? Task.CompletedTask), probe, CliPathInstallers.Create(probe, _userHome), _appState, surface, shimTarget,
            _shutdown.Token, autoActionsPermanentlyClosed, _wizardPathLink, () => _adoption?.FoundInstall == true,
            restoreClaimed: OperatingSystem.IsWindows());

        // The delegate below and the claims store must share one root: TryConsume takes the config
        // lock this delegate then reads under.
        var consentFlip = new ConsentFlipCoordinator(
            service, ops, new ConsentFlipClaims(_config),
            () => ResolveConsentFlipIdentity(_config, _localRoot), surface, _appState, _shutdown.Token);

        return (lifecycle, shimOffer, consentFlip, surface, probe, cli);
    }

    // Through the lifecycle surface once there is one, so the takeover's dialog never opens over another lifecycle prompt.
    Task<bool> ConfirmAdoptionAsync(LifecyclePrompt prompt, CancellationToken ct) =>
        _lifecycleSurface is { } surface ? surface.ConfirmAsync(prompt, ct) : ConfirmLifecyclePromptAsync(prompt, ct);

    // Only an installed bundle on macOS takes over another install; anywhere else the coordinator just releases the
    // shim offer's wait.
    CliAdoptionCoordinator BuildCliAdoption(DaemonMutationLane lane, IProcessRunner runner, ILoginShellProbe probe) {
        var root = InstallLocation.BundleRoot(Environment.ProcessPath);
        var kind = InstallLocation.Classify(root, _userHome.Path);
        if (!OperatingSystem.IsMacOS() || root is null || kind is not (InstallLocationKind.Applications or InstallLocationKind.UserApplications)
         || CliPathInstallers.Create(probe, _userHome) is not { } shim)
            return new CliAdoptionCoordinator(null, _time, LifecycleLog.Write, _shutdown.Token);

        var bundle    = new AdoptionBundle(root, Path.Combine(Program.Host.CliDirectory, CliResolver.BundledCliFileName),
            CapacitorVersion.CurrentDisplay(), kind == InstallLocationKind.Applications);
        var store     = new AdoptionRecordStore(_config);
        var harnesses = HarnessRegistry.FromEnvironment(_userHome);
        var folders   = KcapLinkFolders.For(_userHome);
        var machine   = new AdoptionMachine(new AdoptionEvidenceReader(runner, probe, _daemonStore, _userHome, root), runner, lane,
            () => _adoptionDaemon, _userHome, harnesses, AccountStore.Beside(_daemonStore), _time);
        var batch     = new AdoptionBatch(machine, store, new AsideRetirement(_config, "cli-adoption-retire"),
            new AdoptionIntegrations(new ApplicationIntegrationRefresh(_config, runner), bundle.Cli, store, _time),
            new AdoptionPathStep(probe, new AdoptedLinkInventory(_config), store, shim, folders),
            new AdoptionNotices(_noticeWindow, store), harnesses, bundle, folders, WritableFolder.Check,
            new PrivilegedSwap(runner, store, _time), ConfirmAdoptionAsync, _config.Directory,
            AdoptionReferenceSites.HomeSites(_userHome, harnesses), LifecycleLog.Write);
        return new CliAdoptionCoordinator(batch, _time, LifecycleLog.Write, _shutdown.Token);
    }

    // A hidden window shows no toast, and its toast overlay exists only once it has loaded.
    MainWindow TrackNoticeWindow(IAppNotifier notifier, MainWindow window) {
        void Publish() => _noticeWindow.OnNext(window is { IsVisible: true, IsLoaded: true } ? notifier : null);
        var visible = window.GetObservable(Visual.IsVisibleProperty).Subscribe(_ => Publish());
        window.Loaded += (_, _) => Publish();
        window.Closed += (_, _) => {
            visible.Dispose();
            _noticeWindow.OnNext(null);
        };
        return window;
    }

    /// A link needs an absolute path that is still there once the app exits.
    internal static string? ShimTargetFor(string? cliPath, bool cliOutlivesApp) =>
        cliOutlivesApp && cliPath is not null && Path.IsPathRooted(cliPath) ? cliPath : null;

    internal static bool IsLocalServer(string? serverUrl, LocalRoot local) =>
        LocalEndpoints.Read(local).Classify(serverUrl) is LocalEndpointClass.Local;

    /// A local server takes no credential, so a sign-in dialog there could only fail; null hides
    /// every sign-in affordance and the Start banner speaks instead.
    internal static Action? SignInRequestFor(bool isLocalServer, Action openSignIn) =>
        isLocalServer ? null : openSignIn;

    // Pure read only — TryConsume already holds this same config lock when this delegate runs, so
    // unreadable config fails closed to an identity that matches nothing (the claim stays pending)
    // rather than throwing inside the two-lock section.
    // Deliberately literal ActiveProfile (no KCAP_PROFILE layering) — a divergence there is fail-safe
    // via the daemon's own identity-conditional ack.
    internal static (string Profile, string Server, string DaemonName) ResolveConsentFlipIdentity(ConfigRoot root, LocalRoot local) {
        if (!ConfigMutator.TryLoadEffective(root, out var config)) return ("", "", "");

        var profileName = config.ActiveProfile;
        var profile     = config.Profiles.GetValueOrDefault(profileName);
        var serverUrl   = LocalEndpoints.Read(local).Canonicalize(profile?.ServerUrl);
        var server      = ServerIdentity.Canonicalize(serverUrl) ?? serverUrl ?? "";
        var daemonName  = DaemonNameResolver.Resolve([], profile?.Daemon?.Name);
        return (profileName, server, daemonName);
    }

    /// <summary>
    /// A FRESH, env-aware identity for the wizard's own daemon-facing calls: the same
    /// <see cref="ProfileResolver"/> precedence <see cref="OnboardingGate.EvaluateAsync"/> uses, never
    /// the resolution the gate was evaluated on, and side-effect-free. Null — never
    /// an empty-string sentinel — when nothing resolves, which is what keeps its factories fail-closed.
    /// </summary>
    internal static (string Profile, string Server, string DaemonName)? ResolveWizardIdentity(ConfigRoot root, ProfileOverrides env, LocalRoot local) {
        if (!ConfigMutator.TryLoadEffective(root, out var config)) return null;

        var resolved = new ProfileResolver(
            config, cliServerUrl: null, env.Url, env.Profile,
            repoConfig: null, repoRemoteUrls: [], repoPath: null, LocalEndpoints.Read(local)).Resolve();

        if (resolved.ProfileName is not { Length: > 0 } profileName) return null;

        var canonicalServer = ServerIdentity.Canonicalize(resolved.ServerUrl);
        if (string.IsNullOrEmpty(canonicalServer)) return null;

        var daemonName = DaemonNameResolver.Resolve([], resolved.Profile?.Daemon?.Name);

        return (profileName, canonicalServer, daemonName);
    }

    /// The daemon name the resolved profile carries, or null when it never saved one.
    internal static string? ResolveConfiguredDaemonName(ConfigRoot root, ProfileOverrides env, LocalRoot local) {
        if (!ConfigMutator.TryLoadEffective(root, out var config)) return null;

        var resolved = new ProfileResolver(
            config, cliServerUrl: null, env.Url, env.Profile,
            repoConfig: null, repoRemoteUrls: [], repoPath: null, LocalEndpoints.Read(local)).Resolve();

        return resolved.Profile?.Daemon?.Name is { Length: > 0 } name ? name : null;
    }

    // A throwaway lane over a fresh resolution: the cached ServerLane is bound to the first profile it
    // saw, and the wizard has only just signed in. Null when the profile names no server.
    async Task<(ServiceProvider Lane, ProfileContext Profiles)?> FreshServerLaneAsync(CancellationToken ct) {
        var (_, profiles) = await ResolveAndEvaluateGateAsync(
            _config, _foreignHttp.GetRequiredService<TokenStore>(), _serverEnv, _localRoot, _time, ct).ConfigureAwait(false);
        if (profiles?.Resolution.ServerUrl is not { Length: > 0 } url) return null;

        var lane = new ServiceCollection()
            .AddSingleton(_config)
            .AddSingleton(profiles)
            .AddSingleton(new CapacitorServer(url, _config, profiles, _localRoot))
            .AddCapacitorHttp(_serverEnv, _machineEnv)
            .BuildValidated();

        return (lane, profiles);
    }

    async Task<IReadOnlyDictionary<string, DaemonNameHolding>> HeldDaemonNamesAsync(CancellationToken ct) {
        try {
            if (await FreshServerLaneAsync(ct).ConfigureAwait(false) is not ({ } lane, { } profiles))
                return FrozenDictionary<string, DaemonNameHolding>.Empty;
            await using var _ = lane;

            var (client, status, _, _) = await lane.GetRequiredService<ICapacitorHttpClient>().ForWaitAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return FrozenDictionary<string, DaemonNameHolding>.Empty;

                return await DaemonNameHolder.HeldElsewhereAsync(client, profiles.Resolution.ServerUrl!, _config, ct).ConfigureAwait(false);
            }
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            Console.Error.WriteLine($"kcap: daemon name lookup failed — offering the configured name: {ex.Message}");
            return FrozenDictionary<string, DaemonNameHolding>.Empty;
        }
    }

    // Sent from the wizard so the dashboard it opens already knows this install. Bounded, so a
    // server that never answers leaves the Done page on a retry rather than a spinner.
    async Task<bool> ReportWizardCliSetupAsync(CancellationToken ct) {
        using var timeout = new CancellationTokenSource(WizardCliSetupReportTimeout, _time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try {
            if (await FreshServerLaneAsync(bounded.Token).ConfigureAwait(false) is not ({ } lane, { } profiles)) return false;
            await using var _ = lane;

            return await ServerCliSetupReport.Sender(lane.GetRequiredService<ICapacitorHttpClient>(), profiles, ReportedCliVersion)(bounded.Token)
                .ConfigureAwait(false);
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            Console.Error.WriteLine($"kcap: cli-setup report from setup failed: {ex.Message}");
            return false;
        }
    }

    static readonly TimeSpan WizardCliSetupReportTimeout = TimeSpan.FromSeconds(30);

    // Null offers every answer: a 404 for the route is silent, and any other miss is logged.
    async Task<VisibilityOptionsResponse?> ReadWizardVisibilityOptionsAsync(CancellationToken ct) {
        using var timeout = new CancellationTokenSource(WizardVisibilityOptionsTimeout, _time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try {
            if (await FreshServerLaneAsync(bounded.Token).ConfigureAwait(false) is not ({ } lane, { } profiles)) {
                Console.Error.WriteLine("kcap: visibility options not read (no server resolved) — offering every answer");
                return null;
            }
            await using var _ = lane;

            var (client, status, _, _) = await lane.GetRequiredService<ICapacitorHttpClient>().ForWaitAsync(bounded.Token).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) {
                    Console.Error.WriteLine($"kcap: visibility options not read ({status}) — offering every answer");
                    return null;
                }

                var read = await ServerVisibilityOptions.ReadAsync(client, profiles.Resolution.ServerUrl!, bounded.Token).ConfigureAwait(false);
                if (read.Problem is { } problem) Console.Error.WriteLine($"kcap: visibility options read failed ({problem}) — offering every answer");

                return read.Offer;
            }
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            Console.Error.WriteLine($"kcap: visibility options read failed — offering every answer: {ex.Message}");
            return null;
        }
    }

    static readonly TimeSpan WizardVisibilityOptionsTimeout = TimeSpan.FromSeconds(10);

    static string? ReportedCliVersion => CliSetupReport.ReportedVersion();

    // Delegates to the ONE shared validator: must agree with OnboardingGate on what counts as a
    // valid server_url (e.g. both reject file://), or a gate-incomplete machine could still pass
    // this precondition into the normal daemon graph.
    internal static string? ValidProfileName(ResolvedProfile? profile) =>
        OnboardingGate.ValidServerUrl(profile?.ServerUrl)
            ? profile!.ProfileName
            : null;

    // The carve-out switch: Incomplete is the only gate outcome that closes auto-actions.
    internal static bool AutoActionsPermanentlyClosed(GateResult gate) => gate is GateResult.Incomplete;

    // A lane that outran the handoff cap still owns a live child, so the
    // graph comes up degraded whatever the gate said — a second automatic mutation would race it.
    internal static bool AutoActionsPermanentlyClosed(GateResult gate, bool laneQuiesced) =>
        AutoActionsPermanentlyClosed(gate) || !laneQuiesced;

    internal const string LaneStillBusyAttention =
        "A daemon operation is still finishing — automatic actions are disabled.";

    // The other half of the post-cap rule: closing auto-actions silently would leave a degraded app
    // that never says so. Exactly one line, and only when the cap actually fired.
    internal static void AnnounceUnquiescedLane(ILifecycleSurface surface, bool laneQuiesced) {
        if (!laneQuiesced) surface.Attention(LaneStillBusyAttention);
    }

    // A gate-evaluation exception must never brick startup — degrades to Incomplete (fail-safe: the app still launches, with auto-actions closed) instead of throwing.
    internal static async Task<(GateResult Gate, ProfileContext? Profiles)> EvaluateGateSafelyAsync(
            Func<CancellationToken, Task<(GateResult Result, ProfileContext Profiles)>> evaluate, CancellationToken ct) {
        try {
            return await evaluate(ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw; // shutdown mid-evaluation — not a gate failure, let the caller's own catch handle it
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: onboarding gate evaluation failed unexpectedly — degrading to Incomplete: {ex.Message}");
            // Only a throw from the resolve itself reaches here — the gate keeps its resolution
            // across a failed evaluation — so there genuinely is nothing to hand back.
            return (new GateResult.Incomplete(GateReason.EvaluationFailed), null);
        }
    }

    // The bundled plugin's Claude hooks start kcap.exe themselves, so on Windows an npm kcap.cmd on PATH
    // leaves them failing while a terminal still resolves kcap.
    static ILoginShellProbe NewTerminalProbe(IProcessRunner runner) =>
        TerminalPathProbe.Create(runner, Environment.GetEnvironmentVariable,
            directStart: File.Exists(Path.Combine(Program.Host.CliDirectory, CliResolver.BundledCliFileName)));

    static CliPin ResolvePinnedCli() =>
        ResolvePinnedCliCore(Environment.GetEnvironmentVariable("KCAP_APP_CLI_PATH"), Program.Host.CliDirectory, File.Exists, Path.GetFullPath);

    // Reads KCAP_APP_CLI_PATH directly: CliResolver.ResolvePath answers "kcap" with no override, which reads the same as a real one.
    internal static CliPin ResolvePinnedCliCore(string? overrideEnv, string cliDirectory, Func<string, bool> fileExists, Func<string, string> getFullPath) {
        if (!string.IsNullOrEmpty(overrideEnv))
            return fileExists(overrideEnv) ? getFullPath(overrideEnv) : new CliPin(null, OverrideMissing: true);
        var bundled = Path.Combine(cliDirectory, CliResolver.BundledCliFileName);
        return fileExists(bundled) ? bundled : null;
    }

    // Drains every non-success outcome: pre-presentation failures/cancellations requeue once, post-presentation ones still ack. Owns the per-run (never persisted) Takeover decline memory.
    internal static async Task ConsumeMutationOutcomesAsync(
            OutcomeChannel channel, ILifecycleSurface surface,
            Func<MutationRequest, CancellationToken, Task<MutationOutcome>> runMutation,
            Func<CancellationToken, Task<string?>> terminalPathAsync, Func<string?> cliVersion, CancellationToken ct,
            Func<string, string?>? attentionCopy = null, Func<string?>? daemonVersion = null,
            Action<string>? attentionUntilAttached = null,
            Func<MutationRequest, CancellationToken, Task<string?>>? replacementCliVersion = null) {
        var declinedTakeoverPairs = new HashSet<(MutationRequest Request, string Token)>();
        try {
            await foreach (var lease in channel.ConsumeAsync(ct)) {
                var presented = false;
                try {
                    await PresentOutcomeAsync(
                            surface, lease.Envelope, runMutation, terminalPathAsync, cliVersion, ct, declinedTakeoverPairs,
                            () => presented = true, attentionCopy, daemonVersion, attentionUntilAttached, replacementCliVersion)
                        .ConfigureAwait(false);
                    lease.Ack(); // ran to completion — whether or not anything needed showing
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    if (presented) lease.Ack(); else lease.CancelLease(); // requeue-once only for a pre-presentation cancellation
                    throw; // let the outer catch end the whole loop, not just this envelope
                } catch (Exception ex) {
                    Console.Error.WriteLine($"kcap app failed to present a mutation outcome: {ex}");
                    if (presented) lease.Ack(); else lease.CancelLease(); // requeue-once only for a pre-presentation failure
                }
            }
        } catch (OperationCanceledException) {
            // shutdown — draining stops; anything still queued is simply not presented
        }
    }

    // Presents one classified outcome exactly once (success never reaches here). `markPresented` marks the UI boundary reached; `declinedTakeoverPairs` defaults fresh per caller.
    internal static async Task PresentOutcomeAsync(
            ILifecycleSurface surface, OutcomeEnvelope envelope,
            Func<MutationRequest, CancellationToken, Task<MutationOutcome>> runMutation,
            Func<CancellationToken, Task<string?>> terminalPathAsync, Func<string?> cliVersion, CancellationToken ct,
            HashSet<(MutationRequest Request, string Token)>? declinedTakeoverPairs = null, Action? markPresented = null,
            Func<string, string?>? attentionCopy = null, Func<string?>? daemonVersion = null,
            Action<string>? attentionUntilAttached = null,
            Func<MutationRequest, CancellationToken, Task<string?>>? replacementCliVersion = null) {
        // The controller that started a reload awaits its outcome and renders it as state in the rail;
        // posting it here too would put a withdrawable condition on a lane nothing can withdraw from.
        if (envelope.Request.Verb == MutationVerb.Reload) {
            var (_, reloadToken) = ClassifyForPresentation(envelope.Outcome);
            Console.Error.WriteLine($"kcap: daemon reload outcome {envelope.Outcome.GetType().Name} ({reloadToken ?? "-"}) is presented by the lifecycle controller");
            markPresented?.Invoke();
            return;
        }

        if (envelope.Request.RetireServiceId is not null &&
            envelope.Outcome is not (MutationOutcome.Succeeded or MutationOutcome.SucceededAfterTimeout)) {
            surface.Attention(SettingsRenameMessage.For(envelope.Request, envelope.Outcome));
            markPresented?.Invoke();
            return;
        }
        if (envelope.Outcome is MutationOutcome.UnconfirmedNoAttach) {
            (attentionUntilAttached ?? surface.Attention)(DaemonEnabler.UnconfirmedStatus(envelope.Request.Verb));
            markPresented?.Invoke();
            return;
        }

        var (recoverySurface, token) = ClassifyForPresentation(envelope.Outcome);
        if (recoverySurface == RecoverySurface.None) return; // success cases only — never enqueued anyway

        // Refused/Failed always resolve a non-null token (Failed falls back to the exit-code
        // token) and AttentionSkew/AttentionRepair's own detail is never null either — every
        // branch below that reaches this point has a real token to name.
        var named = token!;
        switch (recoverySurface) {
            case RecoverySurface.Takeover: {
                var declined = declinedTakeoverPairs ?? [];
                var pairKey = (envelope.Request, named);
                if (declined.Contains(pairKey)) {
                    Console.Error.WriteLine($"kcap: daemon replacement still needed ({named}); already declined this run");
                    surface.Attention("Daemon service replacement is still needed. Restart kcap to review it again.");
                    markPresented?.Invoke();
                    break;
                }

                var pathDegraded = await terminalPathAsync(ct).ConfigureAwait(false) is null;
                var replace = envelope.Request with { Verb = MutationVerb.Replace };
                // Probed now, not cached: the replace runs whichever kcap the lane resolves when it runs.
                var target = replacementCliVersion is null ? cliVersion() : await replacementCliVersion(replace, ct).ConfigureAwait(false);
                var prompt = DaemonLifecycleController.WithVersionChange(
                    new LifecyclePrompt(LifecyclePrompt.KindTakeover, null, cliVersion(), pathDegraded, DaemonLifecycleController.TakeoverDisclosure),
                    daemonVersion?.Invoke(), target);
                var accepted = await surface.TryConfirmAsync(prompt, ct).ConfigureAwait(false);
                if (accepted is null) { ct.ThrowIfCancellationRequested(); throw new OperationCanceledException(ct); } // cancelled before the dialog ever ran — never presented
                markPresented?.Invoke(); // the dialog was shown and answered — everything after this is post-presentation
                if (accepted.Value) {
                    // No app-side evidence revalidation on accept: a stale Accept only fails coded (28/29, under the CLI's transaction lock) and re-arrives as a fresh outcome.
                    _ = await runMutation(replace, ct).ConfigureAwait(false);
                } else {
                    declined.Add(pairKey);
                    Console.Error.WriteLine($"kcap: daemon replacement declined ({named})");
                    surface.Status("Daemon service replacement was skipped. Restart kcap to review it again.");
                }
                break;
            }
            case RecoverySurface.Reinstall:
                // Token stays in the log for support; the banner names the action, not the wire code.
                Console.Error.WriteLine($"kcap: daemon package inconsistent ({named}) — reinstall needed");
                surface.Attention("This kcap install looks broken. Reinstall kcap, then try again.");
                markPresented?.Invoke();
                break;
            case RecoverySurface.Attention:
            case RecoverySurface.Storage: {
                if ((attentionCopy ?? AttentionCopyFor)(named) is { } copy) {
                    surface.Attention(copy);
                } else {
                    // Opaque tokens are for the log — a bare "needs attention (token)" banner helps nobody.
                    Console.Error.WriteLine($"kcap: daemon mutation needs attention ({named}) — not shown in the UI");
                }
                markPresented?.Invoke();
                break;
            }
        }
    }

    /// User-facing line for Attention/Storage outcomes. Null means log-only — never surface a
    /// machine token the operator cannot act on.
    internal static string? AttentionCopyFor(string token) => token switch {
        "daemon_renamed_restart_app" => "The daemon was renamed. Restart this app before managing it.",
        "profile_switched_restart_app" => "The profile was switched. Restart this app before managing the daemon.",
        "cli_not_found"            => "kcap CLI not found. Can't manage the daemon from this app.",
        "cli_override_missing"     => "KCAP_APP_CLI_PATH names a file that does not exist. Fix or unset it, then restart this app.",
        // App↔CLI floor — never "for the daemon"; this gate runs before any daemon contact.
        "cli_below_floor"          => "This kcap is too old for this app. Update kcap, then press Start daemon.",
        "cli_version_unknown"      => "kcap did not answer a version check. Run `kcap --version` in a terminal, then try again.",
        "no_server_configured"     => "No server is configured. Sign in or run setup first.",
        "consent_seed_unwritable"  => "Couldn't write consent data. Check permissions on the kcap config directory.",
        "internal_error"           => "Couldn't finish daemon setup. Press Start daemon to try again.",

        "verify_viability" or "verify_hello_validation" or "verify_start_gate" or "verify_start_gate_drift"
            or "daemon_start_gate"
            => "The daemon didn't come up cleanly. Press Start daemon to try again.",

        "verify_readiness_timeout" or "verify_contended" or "verify_rollback_budget"
            or "verify_restore_verification" or "verify_stop_unconfirmed" or "verify_bootout_unknown"
            => "Daemon setup didn't finish in time. Press Start daemon to try again.",

        // Nothing was written: the existing unit could not be read, so no install over it would be rolled back.
        "verify_unit_unreadable"
            => "The daemon service unit couldn't be read, so nothing was replaced. "
             + "Run `kcap daemon service uninstall --name <name>`, then press Start daemon.",

        "stale_txn_marker"
            => "A previous daemon setup didn't finish. Press Start daemon to try again.",

        "running_without_daemon_pid"
            => "The daemon service is loaded but no process is attached. Press Start daemon to repair.",

        "daemon_running_outside_service"
            => "A daemon is running outside the service. Press Start daemon to repair.",

        "ownership_mismatch" or "ownership_unknown" or "instance_pid_mismatch"
            or "instance_changed_during_classification" or "unreachable_with_recorded_owner"
            => "Another daemon may already be running for this name. Stop it, then press Start daemon.",

        "server_or_name_mismatch" or "identity_inconsistent"
            => "This daemon doesn't match the configured server or name. Check setup, then press Start daemon.",

        _ => null,
    };

    /// The launcher sentences name that window's Start daemon button. The wizard's retry control
    /// is whichever action the daemon step is showing, so those sentences keep the fact and drop the button.
    internal static string? WizardAttentionCopyFor(string token) =>
        AttentionCopyFor(token)?
            .Replace("Press Start daemon to try again.", "Try again from this step.", StringComparison.Ordinal)
            .Replace("Press Start daemon to repair.", "Try again from this step.", StringComparison.Ordinal)
            .Replace("then press Start daemon.", "then try again from this step.", StringComparison.Ordinal);

    // Only these AttentionSkew tokens route to Takeover; every other AttentionSkew/AttentionRepair stays Attention.
    static readonly HashSet<string> TakeoverRoutedSkewTokens = ["missing_capability_consent_3", "daemon_below_floor", "pre_slice_evidence"];

    internal static (RecoverySurface Surface, string? Token) ClassifyForPresentation(MutationOutcome outcome) => outcome switch {
        MutationOutcome.Refused(var reason, var surface)              => (surface, reason),
        MutationOutcome.Failed(var exitCode, var reason, var surface) => (surface, reason ?? VerifyExitCodes.Token(exitCode)),
        MutationOutcome.AttentionSkew(var detail) =>
            (TakeoverRoutedSkewTokens.Contains(detail) ? RecoverySurface.Takeover : RecoverySurface.Attention, detail),
        MutationOutcome.AttentionRepair(var detail) => (RecoverySurface.Attention, detail),
        _ => (RecoverySurface.None, null),
    };

    Task<bool> ConfirmLifecyclePromptAsync(LifecyclePrompt prompt, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => {
            // A finished update's window would otherwise sit under the prompt as a second dialog.
            _closeUpdateFinishWindow?.Invoke();
            return ShowLifecyclePromptDialogAsync(DialogOwner(), prompt, ct);
        });

    AppState? TakeStartupState() {
        var state = _startupState;
        _startupState = null;
        return state;
    }

    // Once only: a later rebuild (after a real close) must not reach for a window that is gone.
    (MainWindow Window, AppState State)? TakeAdoptableWindow() {
        var window = _adoptableWindow;
        _adoptableWindow = null;
        return window is { Window.IsVisible: true } ? window : null;
    }

    // The wizard owns dialogs while wizard-first mode is up — no main window exists yet.
    Window? DialogOwner() =>
        _wizardWindow is { IsVisible: true } wizard ? wizard
        : _coordinator?.Window is { IsVisible: true } main ? main
        : null;

    internal static Task<bool> ShowLifecyclePromptDialogAsync(Window? owner, LifecyclePrompt prompt, CancellationToken ct) {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return ShowLifecycleDialog(owner, new LifecyclePromptViewModel(prompt, tcs), tcs, ct);
    }

    /// The answer, and whether the prompt's choice was ticked when it was accepted.
    internal static async Task<(bool Accepted, bool Chosen)> ShowLifecycleChoiceDialogAsync(
            Window? owner, LifecyclePrompt prompt, CancellationToken ct) {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new LifecyclePromptViewModel(prompt, tcs);
        var accepted = await ShowLifecycleDialog(owner, viewModel, tcs, ct).ConfigureAwait(true);
        return (accepted, accepted && viewModel.ChoiceChecked);
    }

    static Task<bool> ShowLifecycleDialog(Window? owner, LifecyclePromptViewModel viewModel, TaskCompletionSource<bool> tcs, CancellationToken ct) {
        var dialog = new LifecyclePromptWindow { DataContext = viewModel };
        // Closing via the titlebar/Esc without Accept/Decline also resolves false —
        // BuildConfirmForceStopWindow's same rule below. TrySetResult is idempotent, so this is a
        // no-op once AcceptCommand/DeclineCommand already resolved it.
        dialog.Closed += (_, _) => tcs.TrySetResult(false);
        WireDialogCancellation(dialog, tcs, ct);

        if (owner is not null) {
            dialog.Show(owner);
        } else {
            dialog.Show();
            dialog.Activate();
        }

        return tcs.Task;
    }

    // ConfirmAndReplaceAsync holds the operation gate across the whole ConfirmAsync await — a
    // dialog left open through a lifetime-cancel (app shutdown or DisposeAsync) must not leave the
    // gate (and therefore QuiescedAsync) blocked on a human who may never come back. Cancellation
    // can arrive on any thread, so the close is posted rather than called inline; the registration
    // is disposed once the dialog resolves on its own so it doesn't outlive the window. Extracted
    // (internal, static) so a test can drive it directly against a real headless window.
    internal static void WireDialogCancellation(Window dialog, TaskCompletionSource<bool> tcs, CancellationToken ct) {
        var registration = ct.Register(() =>
            Dispatcher.UIThread.Post(() => { if (!tcs.Task.IsCompleted) dialog.Close(); }));
        tcs.Task.ContinueWith(_ => registration.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal static string ActivityStatKey(DaemonStore store, string daemonName) {
        var path = store.ConsentLogPath(daemonName);
        return ActivityStatKey(path + ".1", path);
    }

    // Combines both log files' (LastWriteTimeUtc, Length) into one comparison key for
    // ActivityViewModel's stat poll. Each file gets its OWN try/catch: `.1` is absent
    // on every fresh install until the first 1MB rotation, and a single shared catch around both
    // files would collapse the WHOLE joined key to the "absent" constant whenever `.1` throws —
    // appends to the live file would then never change the key, and the Activity tab would go
    // stale until the tab is reselected. FileInfo.Length throws FileNotFoundException on a
    // missing file (unlike File.GetLastWriteTimeUtc, which returns a sentinel instead) — that
    // throw is what carries a clean per-file absence into that file's own "absent" branch. Takes
    // both paths directly (rather than a daemon name) so a test can point it at a temp directory
    // without redirecting any real daemon-dir resolution.
    internal static string ActivityStatKey(string p1Path, string livePath) => $"{StatOf(p1Path)}|{StatOf(livePath)}";

    static string StatOf(string path) {
        try {
            return $"{File.GetLastWriteTimeUtc(path).Ticks}:{new FileInfo(path).Length}";
        } catch {
            return "absent";
        }
    }

    // Composed here (not inside AgentActionService): the service only awaits the
    // seam; every UI concern — the dialog itself, choosing an owner, marshaling onto the UI
    // thread — lives at this composition root, same as ShellUrlOpener/LocalControlOps above.
    Task<bool> ConfirmForceStopAsync(string label) =>
        Dispatcher.UIThread.InvokeAsync(() => ShowConfirmForceStopDialogAsync(label));

    // Runs ON the UI thread (guaranteed by the InvokeAsync call above — never call this directly
    // from a background thread). Owner = the main window only while it's actually VISIBLE
    // (IsVisible, which Window.Show()/Hide() toggle) — a hide-to-tray
    // stop must still surface the prompt, so it shows standalone and pulls itself forward instead
    // of silently attaching to a window nobody can see.
    Task<bool> ShowConfirmForceStopDialogAsync(string label) {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = BuildConfirmForceStopWindow(label, tcs);

        if (DialogOwner() is { } owner) {
            dialog.Show(owner);
        } else {
            dialog.Show();
            dialog.Activate();
        }

        return tcs.Task;
    }

    // "Stop anyway" is destructive, so Enter does not press it; Esc cancels. Closing via the
    // titlebar without clicking either button also resolves false — TrySetResult is idempotent,
    // so whichever path runs first wins and the other is a no-op.
    internal static Window BuildConfirmForceStopWindow(string label, TaskCompletionSource<bool> tcs) {
        var cancelButton = new Button { Content = "Cancel", IsCancel = true, Classes = { "kcapChip" } };
        var stopButton = new Button { Content = "Stop anyway", Classes = { "kcapDangerFill" } };

        var window = new Window {
            Title = "Stop review participant?",
            Icon = ProductIcon.WindowIcon,
            Background = KcapBrush("KcapCanvasBrush"),
            Foreground = KcapBrush("KcapTextBrush"),
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel {
                Margin = new Thickness(20),
                Spacing = 16,
                Children = {
                    new TextBlock {
                        Text = $"{label} is a review participant. Stopping it will strand its flow. Stop anyway?",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancelButton, stopButton },
                    },
                },
            },
        };

        stopButton.Click += (_, _) => { tcs.TrySetResult(true); window.Close(); };
        cancelButton.Click += (_, _) => { tcs.TrySetResult(false); window.Close(); };
        window.Closed += (_, _) => tcs.TrySetResult(false);

        return window;
    }

    // Runs on the UI thread. Deleting is destructive, so Enter does not press it; Esc or closing cancels.
    static Task<bool> ShowConfirmDeleteSessionAsync(Window? owner, string label) {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelButton = new Button { Content = "Cancel", IsCancel = true, Classes = { "kcapChip" } };
        var deleteButton = new Button { Content = "Delete", Classes = { "kcapDangerFill" } };
        var window = new Window {
            Title = "Delete session from kcap?",
            Icon = ProductIcon.WindowIcon,
            Background = KcapBrush("KcapCanvasBrush"),
            Foreground = KcapBrush("KcapTextBrush"),
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Content = new StackPanel {
                Margin = new Thickness(20),
                Spacing = 16,
                Children = {
                    new TextBlock {
                        Text = $"Delete \u201c{label}\u201d from kcap? kcap stops recording it on this machine and removes its data from the server. A running agent keeps sending its output until you stop it. This can't be undone.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new StackPanel {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancelButton, deleteButton },
                    },
                },
            },
        };
        deleteButton.Click += (_, _) => { tcs.TrySetResult(true); window.Close(); };
        cancelButton.Click += (_, _) => { tcs.TrySetResult(false); window.Close(); };
        window.Closed += (_, _) => tcs.TrySetResult(false);
        if (owner is { IsVisible: true }) window.Show(owner);
        else {
            window.Show();
            window.Activate();
        }
        return tcs.Task;
    }

    // Async-safe shutdown: ShutdownRequested fires on the UI thread and can be cancelled, so the
    // FIRST pass defers it (e.Cancel = true), cancels the shutdown token (abandoning any
    // in-flight StartDaemonAsync WAIT — never the spawned daemon), and disposes the service in
    // the background (no live socket read/child-process wait may survive app exit).
    // Once that completes, TryShutdown() re-raises this same event; the SECOND pass is let
    // through. This never blocks the UI thread on the async disposal.
    void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e) {
        // Nothing to tear down in this mode; a quit mid-run would leave kcap half removed.
        if (_uninstallRun is { } uninstall) {
            e.Cancel = uninstall.IsBusy;
            return;
        }
        // Navigation's twin of BeginShutdownPass rule 1, and for the same reason: applied on EVERY
        // pass, before the confirmed-pass early return, so a window the coordinator builds BETWEEN
        // the passes can neither open a workspace nor keep one attached.
        // A throw here on the confirmed pass would leave the process running with its tray icon already gone.
        try {
            LatchNavigation();
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app failed to release its windows during shutdown: {ex}");
        }
        if (!BeginShutdownPass(_coordinator, _shutdownConfirmed)) return;

        e.Cancel = true;
        _shutdown.Cancel();
        _ = StartShutdownAsync();
    }

    // The flag is raised BEFORE the disposal runs, and that ordering is what lets the pass close a
    // dialog that cancels its own close while busy (settings, feedback). A second call — a rapid
    // double Cmd+Q — finds disposal already in flight and does nothing.
    internal Task StartShutdownAsync() {
        if (_shutdownStarted) return Task.CompletedTask;
        _shutdownStarted = true;
        return ShutDownEvenIfDisposalFailsAsync(DisposeAndShutdownAsync, () => _shutdownConfirmed = true,
            ApplicationLifetime as IClassicDesktopStyleApplicationLifetime, _exitCode, SettleCommittingWorkAsync, HandOverOnExit);
    }

    void HandOverOnExit() {
        LifecycleLog.Write("app_exiting", ("exit_code", _exitCode.ToString(CultureInfo.InvariantCulture)));
        if (!_setupRestarting && !_uninstalling) _updates?.ApplyPendingOnExit();
    }

    // A disposal that fails before the confirmed pass would otherwise leave every later quit cancelled.
    internal static async Task ShutDownEvenIfDisposalFailsAsync(
            Func<Task> disposeAndShutDown, Action markConfirmed, IClassicDesktopStyleApplicationLifetime? desktop, int exitCode,
            Func<Task>? settle = null, Action? applyOnExit = null) {
        try {
            await disposeAndShutDown();
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app failed to dispose its services during shutdown: {ex}");
            try {
                if (settle is not null) await Dispatcher.UIThread.InvokeAsync(settle);
            } catch (Exception settleFailure) {
                Console.Error.WriteLine($"kcap app failed to settle its running work during shutdown: {settleFailure}");
            }
            if (desktop is null) markConfirmed();
            else await Dispatcher.UIThread.InvokeAsync(() => DisposeAndConfirmShutdownAsync(null, markConfirmed, desktop, exitCode, applyOnExit));
        }
    }

    // TryShutdown runs the ShutdownRequested handlers and lets a window refuse to close. By now everything is
    // disposed and the tray icon is gone, so a throw or a refusal must not keep the process alive.
    static void ExitProcessLoop(IClassicDesktopStyleApplicationLifetime desktop, int exitCode) {
        try {
            if (desktop.TryShutdown(exitCode)) return;
            Console.Error.WriteLine("kcap app: a window refused to close during shutdown; exiting anyway.");
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app failed to shut down cleanly; exiting anyway: {ex}");
        }
        try {
            desktop.Shutdown(exitCode);
        } catch (Exception ex) {
            // The forced shutdown ends the main loop even when closing a window throws.
            Console.Error.WriteLine($"kcap app failed to close a window during shutdown: {ex}");
        }
    }

    // Split out of OnShutdownRequested so a test can drive BOTH passes (the event itself needs a
    // live App and a real lifetime, over a composition that needs a real daemon). Two rules, in
    // this order:
    //
    // 1. QuitInProgress is flagged on EVERY pass — including the confirmed one, which is why this
    //    runs before the guard below. A coordinator that only comes into existence BETWEEN the
    //    passes (quit or an OS logout arriving while startup is still resolving — or still showing
    //    the wizard — with StartAsync's continuation then building the window during the deferred
    //    disposal's await)
    //    would otherwise still have hide-on-close armed when the second pass closes the windows:
    //    the window cancels its own close, DoShutdown aborts with windows still open, and every
    //    later quit early-returns on _shutdownConfirmed — an app that can only be force-quit.
    //    Setting it again on a pass that already set it is a no-op.
    // 2. The confirmed (second) pass is let through untouched — no e.Cancel — which is what the
    //    caller's early return preserves.
    internal static bool BeginShutdownPass(MainWindowCoordinator? coordinator, bool shutdownConfirmed) {
        coordinator?.QuitInProgress = true;
        return !shutdownConfirmed;
    }

    // Synchronous, on the ShutdownRequested (UI) thread: the live workspace is unhooked and its
    // teardown REGISTERED here, so the drain below can only ever seal a set that already contains
    // it. The gate is latched even with no window ever built — a window built later still sees it.
    void LatchNavigation() {
        // Unhook the workspace while its chats can still save their reading positions.
        (_coordinator?.Window?.DataContext as MainWindowViewModel)?.LatchShutdown();
        _notificationAccessPrompt?.Dispose();
        _desktopNotifications?.Dispose();
        _appearanceSubscription?.Dispose();
        _colorScheme?.Dispose();
        _desktopExperimentSubscriptions.Dispose();
        _desktopAppearance?.Dispose();
        _notificationBadgeSubscription?.Dispose();
        _windowLifecycle?.SetPendingNotificationCount(0);
        _navigation.Latch();
    }

    internal Task DisposeAndShutdownAsync() => DisposeAppAsync(shutdown: true);

    async Task DisposeAppAsync(bool shutdown) {
        // FIRST, before quiesce (which can wait a full minute) and before any disposal: a live
        // workspace holds a terminal attach on the daemon socket, and the clamp it implies must be
        // released for every other viewer as early as possible. Bounded at 5s and never throws.
        //
        // Keep the UI context for the dialog closes below. Later quiesce awaits may resume on a
        // worker thread; the final UI disposal explicitly returns to the dispatcher.
        await _workspaceTeardown.DrainAsync();
        if (_chatReadingPositions is { } positions) {
            try { await positions.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2), _time); } catch (TimeoutException) { }
        }
        // Mark saves run in the background, and a background write does not hold the process open.
        if (_chatMarksFiles is { } marks) {
            try { await marks.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2), _time); } catch (TimeoutException) { }
        }

        // Still on the UI thread (required by Close), and before the quiesce below: the dialog's
        // own close path cancels a live re-auth attempt — or lets a commit already past the
        // boundary finish — and the await stops the process exiting under it. Closed assigns
        // _reauthSettle synchronously, so reading it after Close observes this close's task.
        if (_signInWindow is { } reauthDialog) reauthDialog.Close();
        if (_settingsWindow is { } settingsDialog) settingsDialog.Close();
        _updateCheckSubscription?.Dispose();
        _updateCheckWindow?.Close();
        _launchApprovals?.Dispose();
        _menuBar?.SetLaunchApprovalsAction(null);
        if (_feedbackWindow is { } feedbackDialog) feedbackDialog.Close();
        await SettleCommittingWorkAsync().ConfigureAwait(false);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
            // Quiesce may resume on a worker thread. UI disposal and the lifetime's final pass
            // both belong on the dispatcher; uninstall keeps that same window and process alive.
            await Dispatcher.UIThread.InvokeAsync(async () => {
                IDisposable?[] ui = [
                    _tray, _trayVm, _promptCoordinator, _consent, _desktopNotifications, _notificationSink,
                    _notificationSessions, _notificationSettings, _permissionFeed, _attention, _handoffDrafts, _commands, _permissions, _accounts, _sessionAccess, _remoteTranscripts,
                    _pullRequestTones, _pendingWakeUps, _launchApprovals, _webWorkspace, _activity, _home, _localServer, _localStack, _rail, _pause, _staleDaemonNudge, _restartPending, _expectedRestart,
                    _adoption,
                ];
                if (shutdown) {
                    await DisposeUiThenConfirmShutdownAsync(ui,
                        DisposeLifecycleAndServiceAsync, () => _shutdownConfirmed = true, desktop, _exitCode,
                        applyOnExit: HandOverOnExit);
                } else {
                    await DisposeUiForUninstallAsync(ui, DisposeLifecycleAndServiceAsync);
                }
            });
        } else {
            await DisposeLifecycleAndServiceAsync();
            if (shutdown) _shutdownConfirmed = true;
        }
    }

    // Safe to run again after a disposal that failed partway: what has settled returns at once.
    async Task SettleCommittingWorkAsync() {
        await RunEachAsync(
            () => { _signInWindow?.Close(); return Task.CompletedTask; },
            () => _reauthSettle ?? Task.CompletedTask,
            () => Task.WhenAll(_settingsImports.Select(async run => await run.CancelAsync().ConfigureAwait(false))),
            // An in-flight sign-in always settles, mutations get a bounded chance
            // to — both while the UI is still up, before teardown.
            () => QuiesceAppAsync(_wizardAuth, _historyImport, _localInstall, _lifecycle, _lane, QuiesceShutdownCap, _time, _localUpgrade,
                _localSearch)).ConfigureAwait(false);
    }

    /// <summary>Runs every step in order even when one fails, so no work that is committing loses its wait to another's
    /// failure. Throws the first failure once all have run.</summary>
    internal static async Task RunEachAsync(params Func<Task>[] steps) {
        ExceptionDispatchInfo? first = null;
        foreach (var step in steps) {
            try {
                await step().ConfigureAwait(false);
            } catch (Exception ex) {
                if (first is null) first = ExceptionDispatchInfo.Capture(ex);
                else Console.Error.WriteLine($"kcap app: another step failed while settling its running work: {ex}");
            }
        }
        first?.Throw();
    }

    // Runs after the UI disposables (DisposeUiThenConfirmShutdownAsync), so _home is already gone
    // when its server clients are torn down here. _lifecycle then goes first (guarded, so a throw
    // never skips _service's disposal); the lane goes LAST — its substrate must outlive any caller
    // still awaiting RunAsync.
    async ValueTask DisposeLifecycleAndServiceAsync() {
        // Budgeted inside and never throws: what the app queued is shipped before the process goes.
        await _telemetry.FlushAndClose().ConfigureAwait(false);
        await DisposeServerClientsAsync().ConfigureAwait(false);
        if (_lifecycle is not null) {
            try {
                await _lifecycle.DisposeAsync().ConfigureAwait(false);
            } catch (Exception ex) {
                Console.Error.WriteLine($"kcap app failed to dispose the daemon lifecycle controller during shutdown: {ex}");
                if (_uninstallRun is not null) throw;
            }
        }
        if (_service is not null) await _service.DisposeAsync().ConfigureAwait(false);
        if (_lane is not null) {
            try {
                await _lane.DisposeAsync().ConfigureAwait(false);
            } catch (Exception ex) {
                Console.Error.WriteLine($"kcap app failed to dispose the daemon mutation lane during shutdown: {ex}");
                if (_uninstallRun is not null) throw;
            }
        }
    }

    // Reached from both teardown paths; the holder memoizes the cleanup, so a second call awaits
    // the first rather than disposing anything again.
    async ValueTask DisposeServerClientsAsync() {
        _directory?.Dispose();
        _sessions?.Dispose();
        _remoteAgents?.Dispose();
        _modelCatalog?.Dispose();
        _githubLinks?.Dispose();
        _githubLinks = null;
        if (_gh is { } gh) { _gh = null; await gh.DisposeAsync().ConfigureAwait(false); }
        if (_serverClients is null) return;
        await _serverClients.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Quiesces shutdown in two phases: sign-in, import and the local install, upgrade and search change finish
    /// uncapped so an in-progress commit, switch or rollback isn't torn down, then lifecycle/lane quiesce
    /// under the cap.</summary>
    internal static async Task QuiesceAppAsync(
            WizardAuthService? auth, HistoryStepViewModel? import, LocalInstallController? install,
            DaemonLifecycleController? lifecycle, DaemonMutationLane? lane, TimeSpan cap, TimeProvider time,
            LocalUpgradeController? upgrade = null, LocalSearchController? search = null) {
        var authTerminal = CancelAndAwaitAuthAsync(auth);
        await RunEachAsync(
            () => import?.CancelActiveRunAsync() ?? Task.CompletedTask,
            () => install?.SettleAsync() ?? Task.CompletedTask,
            () => upgrade?.SettleAsync() ?? Task.CompletedTask,
            () => search?.SettleAsync() ?? Task.CompletedTask,
            () => authTerminal,
            () => AwaitQuiescedAsync(() => QuiesceLifecycleAndLaneAsync(lifecycle, lane), cap, time)).ConfigureAwait(false);
    }

    // Composes the controller's QuiescedAsync with the lane's (covers main-window Start/Retry too); CancellationToken.None — the bound is AwaitQuiescedAsync's own race against Task.Delay(cap).
    internal static async Task QuiesceLifecycleAndLaneAsync(DaemonLifecycleController? lifecycle, DaemonMutationLane? lane) {
        var waits = new List<Task>(2);
        if (lifecycle is not null) waits.Add(lifecycle.QuiescedAsync());
        if (lane is not null) waits.Add(lane.QuiescedAsync(CancellationToken.None));
        if (waits.Count > 0) await Task.WhenAll(waits).ConfigureAwait(false);
    }

    // The shutdown cap: QuiescedAsync itself is unbounded (it just waits for the gate), so this is what
    // keeps a stuck internal mutation from hanging shutdown forever — DisposeAsync's own eventual
    // lifetime-cancel is still the backstop if the cap is reached. Static + delegate-shaped so a
    // test can drive it without a live controller. False means the cap fired
    // with work still live, which the wizard handoff turns into a degraded (auto-actions closed)
    // graph.
    internal static async Task<bool> AwaitQuiescedAsync(
            Func<Task> quiescedAsync, TimeSpan cap, TimeProvider time) {
        return await quiescedAsync().FinishedWithinAsync(cap, time).ConfigureAwait(false);
    }

    // Split out of DisposeAndShutdownAsync so a test can pin the ordering with a recording list.
    // The UI-thread-owned disposables go first, synchronously on the UI thread this runs on (the
    // ShutdownRequested thread), so the menu-bar icon is gone before TryShutdown; the deferred
    // pass follows.
    internal static Task DisposeUiThenConfirmShutdownAsync(
            IReadOnlyList<IDisposable?> uiDisposables, Func<ValueTask>? disposeAsync, Action markConfirmed,
            IClassicDesktopStyleApplicationLifetime desktop, int exitCode, Action? applyOnExit = null) {
        DisposeAll(uiDisposables, "shutdown");
        return DisposeAndConfirmShutdownAsync(disposeAsync, markConfirmed, desktop, exitCode, applyOnExit);
    }

    // In-place uninstall cannot rely on process exit to stop a service whose disposal failed.
    // Drain the rest, then refuse destructive cleanup when any UI service failed to close.
    internal static async Task DisposeUiForUninstallAsync(IReadOnlyList<IDisposable?> uiDisposables, Func<ValueTask> disposeAsync) {
        var uiDisposed = DisposeAll(uiDisposables, "uninstall");
        await disposeAsync();
        if (!uiDisposed) throw new InvalidOperationException("Some app services could not close. Close kcap and try uninstall again.");
    }

    // Per-entry guard for the same reason DisposeAndConfirmShutdownAsync wraps its disposeAsync: a
    // throw here must never skip the remaining disposables, markConfirmed or TryShutdown —
    // _shutdownConfirmed would stay false while _shutdownStarted stayed true, cancelling every
    // later quit forever. Null entries are the "that step never ran" case.
    static bool DisposeAll(IReadOnlyList<IDisposable?> disposables, string phase) {
        var succeeded = true;
        foreach (var disposable in disposables) {
            try {
                disposable?.Dispose();
            } catch (Exception ex) {
                Console.Error.WriteLine($"kcap app failed to dispose a UI service during {phase}: {ex}");
                succeeded = false;
            }
        }
        return succeeded;
    }

    // Split out of DisposeAndShutdownAsync so a test can drive the full deferred-shutdown pass —
    // dispose, THEN mark confirmed, THEN shut down carrying an exit code — against a fake
    // IClassicDesktopStyleApplicationLifetime, without needing a live App instance.
    // `disposeAsync` is a delegate (not the concrete DaemonClientService) so a test can inject a
    // throwing disposal without depending on how DaemonClientService itself might fail.
    // TryShutdown carries `exitCode`: its default of 0 would let Cmd+Q while the startup-error
    // window shows overwrite the failure exit code with success. `markConfirmed` MUST run before
    // `TryShutdown`, because TryShutdown can re-raise ShutdownRequested synchronously and
    // OnShutdownRequested's early-return guard (`if (_shutdownConfirmed) return;`) depends on
    // that happening first.
    internal static async Task DisposeAndConfirmShutdownAsync(
            Func<ValueTask>? disposeAsync, Action markConfirmed, IClassicDesktopStyleApplicationLifetime desktop,
            int exitCode, Action? applyOnExit = null) {
        // A throwing disposeAsync must never skip markConfirmed/TryShutdown — otherwise
        // _shutdownConfirmed is never set while _shutdownStarted stays true, and every later
        // quit is cancelled forever.
        try {
            if (disposeAsync is not null) await disposeAsync();
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app failed to dispose the daemon client service during shutdown: {ex}");
        } finally {
            markConfirmed();
            // Last, after every disposal: the updater waits at most 60 s for this process to exit,
            // and the quiesce above can use all of that on its own.
            try {
                applyOnExit?.Invoke();
            } catch (Exception ex) {
                Console.Error.WriteLine($"kcap app failed to hand the pending update to the updater: {ex}");
            }
            ExitProcessLoop(desktop, exitCode);
        }
    }
}
