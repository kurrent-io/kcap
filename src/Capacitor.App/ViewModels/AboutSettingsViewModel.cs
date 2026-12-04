using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.App.Services.Update;
using Capacitor.App.Views;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Telemetry.Catalog;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// What is installed on this computer and how to update it, in one place a bug report can copy from.
public sealed class AboutSettingsViewModel : ReactiveObject, IDisposable {
    readonly CompositeDisposable _subscriptions = new();
    readonly CancellationTokenSource _lifetime;
    readonly Func<CancellationToken, Task<string?>> _cliVersion;
    readonly Func<bool, Task>? _setBetaUpdates;
    readonly DesktopUsage _usage;
    readonly AppUpdateSettings? _updateSettings;
    bool _betaUpdates;
    bool _automaticUpdateChecks;
    int  _checkRequest;
    Task _checkSaves = Task.CompletedTask;

    public AboutSettingsViewModel(IDaemonClientService service, Func<CancellationToken, Task<string?>> cliVersion,
            LocalStackViewModel? localStack = null, IObservable<UpdateMenuItem>? updateMenu = null, Func<Task>? updateAction = null,
            IUrlOpener? opener = null, Func<bool>? followsBetas = null, Func<bool, Task>? setBetaUpdates = null,
            AppUpdateSettings? updateSettings = null, CancellationToken appLifetime = default, DesktopUsage? usage = null) {
        _usage = usage ?? DesktopUsage.Off;
        _cliVersion = cliVersion;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(appLifetime);
        LocalStack = localStack;
        _setBetaUpdates = setBetaUpdates;
        _betaUpdates = followsBetas?.Invoke() ?? false;
        _updateSettings = updateSettings;
        if (updateSettings?.Read() is { } updates) {
            _automaticUpdateChecks = updates.CheckEnabled;
            AutomaticUpdateChecksManaged = updates.CheckManaged;
            UpdateFeedAddress = updates.Feed ?? "";
            UpdateFeedManaged = updates.FeedManaged;
            UpdateFeedInUse = updates.EffectiveFeed;
            ManagedSettings = updates.ManagedKeys.Count == 0 ? null
                : $"Set by your organization ({string.Join(", ", updates.Origins)}):\n{string.Join('\n', updates.ManagedKeys)}";
        }
        // The service keeps its last snapshot after a disconnect, so the version only stands while attached.
        service.Status.CombineLatest(service.Snapshots.Select(s => MainWindowViewModel.StripBuildMetadata(s.Daemon.Version)),
                (status, version) => status.State == AttachState.Connected ? version : "")
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(v => DaemonVersion = v.Length > 0 ? v : null)
            .DisposeWith(_subscriptions);
        service.Status.CombineLatest(service.Snapshots.Select(s => (DaemonInfoDto?)s.Daemon).StartWith((DaemonInfoDto?)null),
                (status, daemon) => (status, daemon))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(t => {
                DaemonStatus = DaemonStatusFor(t.status, t.daemon);
                var attached = t.status.State == AttachState.Connected ? t.daemon : null;
                ServerConnection = DaemonStatusText.Server(t.status, t.daemon);
                RunningAgents = attached is null ? null
                    : attached.MaxAgents == 0 ? $"{attached.ActiveAgents} running · no limit"
                    : $"{attached.ActiveAgents} running · limit {attached.MaxAgents}";
            })
            .DisposeWith(_subscriptions);
        updateMenu?.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(item => Update = item)
            .DisposeWith(_subscriptions);
        var links = opener ?? new ShellUrlOpener();
        SaveUpdateFeedCommand = ReactiveCommand.CreateFromTask(SaveUpdateFeedAsync).DisposeWith(_subscriptions);
        UpdateCommand = ReactiveCommand.CreateFromTask(updateAction ?? (() => Task.CompletedTask)).DisposeWith(_subscriptions);
        OpenDocsCommand = ReactiveCommand.Create(() => LinkPolicy.Open(links, AppMenuBar.DocsUrl)).DisposeWith(_subscriptions);
        OpenReleaseNotesCommand = ReactiveCommand.Create(() => LinkPolicy.Open(links, AppMenuBar.ChangelogUrl)).DisposeWith(_subscriptions);
    }

    public string AppVersion => Services.AppVersion.Display;
    public LocalStackViewModel? LocalStack { get; }

    public string? DaemonVersion {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(VersionReport));
        }
    }

    /// The attach to this machine's daemon, with its name while attached.
    public string DaemonStatus {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "connecting";

    /// The daemon's own connection to its server, and which server; null while not attached.
    public string? ServerConnection {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Agents running on the daemon against its configured limit; null while not attached.
    public string? RunningAgents {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    internal static string DaemonStatusFor(AttachStatus status, DaemonInfoDto? daemon) => DaemonStatusText.Attach(status, daemon);

    public string? CliVersion {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(VersionReport));
        }
    }

    public UpdateMenuItem? Update {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(UpdateVisible));
            this.RaisePropertyChanged(nameof(BetaUpdatesVisible));
        }
    }

    public bool UpdateVisible => Update is { Visible: true };

    public bool BetaUpdatesVisible => UpdateVisible && _setBetaUpdates is not null;

    public bool BetaUpdates {
        get => _betaUpdates;
        set {
            if (_setBetaUpdates is null || value == _betaUpdates) return;
            this.RaiseAndSetIfChanged(ref _betaUpdates, value);
            _usage.SettingChanged(SettingId.BetaUpdates, value);
            _ = _setBetaUpdates(value);
        }
    }

    public bool UpdateSettingsVisible => _updateSettings is not null;

    /// Whether the app looks for updates on its own; a manual check stays available either way.
    public bool AutomaticUpdateChecks {
        get => _automaticUpdateChecks;
        set {
            if (_updateSettings is null || AutomaticUpdateChecksManaged || value == _automaticUpdateChecks) return;
            this.RaiseAndSetIfChanged(ref _automaticUpdateChecks, value);
            _ = SaveCheckAsync(value);
        }
    }

    public bool AutomaticUpdateChecksManaged { get; }
    public bool AutomaticUpdateChecksEditable => !AutomaticUpdateChecksManaged;

    /// The user's own feed, empty for the default.
    public string UpdateFeedAddress {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public bool UpdateFeedManaged { get; }
    public bool UpdateFeedEditable => !UpdateFeedManaged;

    /// The feed this run checks.
    public string? UpdateFeedInUse { get; }

    public string? UpdateSettingsMessage {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Every managed setting, one per line; null when nothing is managed.
    public string? ManagedSettings { get; }

    public ReactiveCommand<Unit, Unit> SaveUpdateFeedCommand { get; }

    // Saves run one after another so an older choice never lands after a newer one, and only the newest decides
    // what the switch shows after a failure: the value actually saved.
    /// <summary>Completes once every update-check save asked for so far has finished.</summary>
    internal Task UpdateCheckSaves => _checkSaves;

    Task SaveCheckAsync(bool enabled) {
        var request = ++_checkRequest;
        var prior   = _checkSaves;
        return _checkSaves = Run();

        async Task Run() {
            await prior.ConfigureAwait(true);
            var failure = await _updateSettings!.SetCheckAsync(enabled).ConfigureAwait(true);
            if (request != _checkRequest) return;

            UpdateSettingsMessage = failure;
            if (failure is null) return;

            _automaticUpdateChecks = _updateSettings.Read().CheckEnabled;
            this.RaisePropertyChanged(nameof(AutomaticUpdateChecks));
        }
    }

    async Task SaveUpdateFeedAsync() {
        if (_updateSettings is null || UpdateFeedManaged) return;
        UpdateSettingsMessage = await _updateSettings.SetFeedAsync(UpdateFeedAddress).ConfigureAwait(true) ?? SavedFeedMessage(_updateSettings.Read());
    }

    static string SavedFeedMessage(AppUpdateSettingsState state) =>
        string.Equals(state.EffectiveFeed, state.Feed ?? UpdateFeed.BaseUrl, StringComparison.Ordinal)
            ? "Saved. The app uses the new feed the next time it opens."
            : $"Saved. KCAP_APP_UPDATE_URL is set on this computer, so the app keeps using {state.EffectiveFeed} while it is.";

    public ReactiveCommand<Unit, Unit> UpdateCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenDocsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenReleaseNotesCommand { get; }

    /// The lines a bug report needs, in the order this page shows them.
    public string VersionReport => string.Join('\n', new[] {
        $"Desktop app: {AppVersion}",
        $"Command line: {CliVersion ?? "unknown"}",
        $"Daemon: {DaemonVersion ?? "not connected"}",
        LocalStack?.Version is { } local ? $"Local server: {local}" : null,
        $"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})",
    }.OfType<string>());

    /// The command line answers by running, so it is read once the page opens rather than at construction.
    public async Task LoadAsync() {
        try {
            var raw = await _cliVersion(_lifetime.Token);
            CliVersion = raw is { Length: > 0 } ? MainWindowViewModel.StripBuildMetadata(raw) : "not found";
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
        } catch (Exception) {
            CliVersion = "not found";
        }
    }

    public void Dispose() {
        _lifetime.Cancel();
        _subscriptions.Dispose();
        _lifetime.Dispose();
    }
}
