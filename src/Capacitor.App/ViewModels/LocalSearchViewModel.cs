using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services.LocalSetup;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Setup.Intelligence;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// <summary>
/// How the local server searches, managed in Settings by running setup again.
/// An upgrade and a search change cannot run together, so each holds the other off.
/// </summary>
public sealed class LocalSearchViewModel : ReactiveObject, IDisposable {
    public static readonly string BusyText = $"Another local setup, upgrade or uninstall is running on {ThisDevice.Name}. Try again once it has finished.";

    static readonly string[] Derived = [
        nameof(Running), nameof(StateText), nameof(CurrentText), nameof(CanApply), nameof(ApplyLabel), nameof(Embeddings),
        nameof(Summary), nameof(ReembedNote),
        nameof(FailureText), nameof(ShowsSettingsLink), nameof(ShowsInlineSettings), nameof(SettingApplied),
        nameof(VectorsFailing), nameof(VectorsWarning), nameof(VectorsFailedText),
    ];

    public const string VectorsWarningName = "Search needs attention: session vectors are not being stored";

    readonly LocalSearchController _search;
    readonly LocalUpgradeController _upgrade;
    readonly Func<LocalEmbeddingSetting?> _readSetting;
    readonly Func<bool>? _builtinModelReady;
    readonly Func<CancellationToken, Task<LocalEmbeddingModelManifest?>> _builtinOffer;
    readonly Func<Task> _reconnect;
    readonly Func<CancellationToken, Task<EmbeddingHealthAnswer?>>? _readHealth;
    readonly Func<CancellationToken, Task<string?>>? _readIntelligenceVendor;
    readonly CancellationToken _shutdown;
    readonly IScheduler _readScheduler;
    readonly CompositeDisposable _disposables = new();
    readonly SerialDisposable _read = new();
    readonly SerialDisposable _offer = new();
    readonly SerialDisposable _health = new();
    readonly SerialDisposable _vendor = new();
    LocalEmbeddingSetting? _current;
    // The setting the last run started from, which a run that records nothing leaves as it was.
    LocalEmbeddingSetting? _beforeRun;
    // A run settled and no setting read has landed since, so the setting on screen predates what it recorded.
    bool _settling;
    EmbeddingHealthAnswer? _healthAnswer;
    bool _canOpenSettings;
    bool _loaded;
    bool _builtinNeedsRetry;
    bool _shown;

    /// <param name="readSetting">The installation's recorded embedding setting; a disk read, run on
    /// <paramref name="readScheduler"/> (the task pool by default), never on the UI thread.</param>
    /// <param name="builtinOffer">The built-in model set the installed stack offers, or null. It fetches the release
    /// manifest, so it is asked only once the search controls have been shown, and then again on every reconnect.</param>
    /// <param name="openSettings">What opens Settings on its Search tab, null while no Settings window can open.</param>
    /// <param name="builtinModelReady">Validates installed model files off the UI thread. Pending or failed setup still needs a retry.</param>
    /// <param name="readHealth">The server's own embeddings report, asked again on every reconnect and whenever the
    /// search controls are shown; null leaves the state of its session vectors unknown.</param>
    /// <param name="readIntelligenceVendor">The vendor the server's background intelligence runs on, or null for none; Cohere
    /// is offered only when it is Cohere. Asked whenever the built-in offer is.</param>
    public LocalSearchViewModel(
            Func<LocalEmbeddingSetting?> readSetting, Func<CancellationToken, Task<LocalEmbeddingModelManifest?>> builtinOffer,
            IObservable<ServerLaneStatus> status, LocalSearchController search,
            LocalUpgradeController upgrade, Func<Task> reconnect, CancellationToken shutdown, IScheduler? readScheduler = null,
            IObservable<Action?>? openSettings = null, Func<bool>? builtinModelReady = null,
            Func<CancellationToken, Task<EmbeddingHealthAnswer?>>? readHealth = null,
            Func<CancellationToken, Task<string?>>? readIntelligenceVendor = null) {
        _search        = search;
        _upgrade       = upgrade;
        _readSetting   = readSetting;
        _builtinModelReady = builtinModelReady;
        _builtinOffer  = builtinOffer;
        _reconnect     = reconnect;
        _readHealth    = readHealth;
        _readIntelligenceVendor = readIntelligenceVendor;
        _shutdown      = shutdown;
        _readScheduler = readScheduler ?? RxSchedulers.TaskpoolScheduler;
        _read.DisposeWith(_disposables);
        _offer.DisposeWith(_disposables);
        _health.DisposeWith(_disposables);
        _vendor.DisposeWith(_disposables);

        Choice = new SearchChoiceViewModel { Reconfiguring = true };
        ReadSetting();
        ReadHealth();

        Observable.Switch(search.WhenAnyValue(x => x.Progress)
                .Select(p => p.Embeddings.Changed.Select(_ => Unit.Default).StartWith(Unit.Default)))
            .Merge(search.WhenAnyValue(x => x.Running).Select(_ => Unit.Default))
            .Merge(upgrade.WhenAnyValue(x => x.Running).Select(_ => Unit.Default))
            .Merge(Choice.Changed.Select(_ => Unit.Default))
            .Subscribe(_ => Refresh())
            .DisposeWith(_disposables);

        search.Settled += OnSettled;
        Disposable.Create(() => search.Settled -= OnSettled).DisposeWith(_disposables);
        upgrade.Settled += OnUpgradeSettled;
        Disposable.Create(() => upgrade.Settled -= OnUpgradeSettled).DisposeWith(_disposables);

        // A setup run from a terminal restarts the server when it changes the model, so a reconnect rereads the setting.
        status
            .Select(s => s.State == ServerLaneState.Connected)
            .DistinctUntilChanged()
            .Skip(1)
            .Where(connected => connected)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(_ => {
                ReadSetting();
                if (_shown) LookUpOffer();
                ReadHealth();
            })
            .DisposeWith(_disposables);

        ApplyCommand        = ReactiveCommand.CreateFromTask(ApplyAsync);
        Action? open = null;
        var settings = openSettings ?? Observable.Return<Action?>(null);
        settings.Subscribe(action => {
            open             = action;
            _canOpenSettings = action is not null;
            Refresh();
        }).DisposeWith(_disposables);
        OpenSettingsCommand = ReactiveCommand.Create(() => open?.Invoke(), settings.Select(action => action is not null));
    }

    public SearchChoiceViewModel Choice { get; }

    public bool Running => _search.Running;

    public LocalEmbeddingProgress Embeddings => _search.Progress.Embeddings;

    /// The current search mode; null until the setting has been read.
    public string? StateText =>
        Running ? "setting up search"
        : !_loaded ? null
        : _current is { Pending: true } ? "search setup pending"
        : CurrentByMeaning && !BuiltinNeedsRetry ? "search by meaning" : "keyword search";

    public string? CurrentText => !_loaded ? null
        : Running ? "Search changes are being applied."
        : _current is { Pending: true } ? "Search changes have not been applied yet."
        : BuiltinNeedsRetry ? "Search works by keyword until the built-in model is ready."
        : _current switch {
            { Model: { } model }                         => $"Searches by meaning with {model}.",
            { Provider: LocalEmbeddingProvider.Builtin } => "Searches by meaning with the built-in model.",
            { Provider: LocalEmbeddingProvider.Cohere }  => "Searches by meaning with Cohere.",
            _                                            => "Searches by keyword unless the server's own settings choose a model.",
        };

    public bool CanApply =>
        _loaded && !Running && !_upgrade.Running && Choice is { Valid: true, AwaitingOffer: false }
     && (Differs(Choice.Choice) || _current is { Pending: true } || BuiltinNeedsRetry && Choice.UseBuiltin);

    public string ApplyLabel => !Running && BuiltinNeedsRetry && Choice.UseBuiltin ? "Try again" : "Save";

    /// The last run's outcome, while it still describes the recorded setting.
    public string? Summary => RunDescribesSetting ? Embeddings.Summary : null;

    public string? ReembedNote => RunDescribesSetting ? Embeddings.ReembedNote : null;

    internal bool SettingApplied => _loaded && !Running && !_upgrade.Running && !BuiltinNeedsRetry
        && _current is { Pending: false, Provider: LocalEmbeddingProvider.None or LocalEmbeddingProvider.Ollama or LocalEmbeddingProvider.Builtin or LocalEmbeddingProvider.Cohere };

    public string? FailureText => !Running && _search.Outcome is LocalInstallOutcome.Failed failed
        ? failed.Affordance == LocalInstallAffordance.Busy ? BusyText : LocalFailureText.For(failed.Code, "Could not finish setting up search. Try again.")
        : null;

    /// The server's model is usable, yet its last session-vector pass failed and stored nothing.
    public bool VectorsFailing =>
        _loaded && !Running && _current is not { Pending: true } && _healthAnswer is { Usable: true, Vectors.State: VectorStorageState.Failing };

    public string? VectorsWarning => VectorsFailing
        ? "Session vectors are not being stored, so search falls back to keywords. The Embeddings page in the server's admin settings says why."
        : null;

    public string? VectorsFailedText => VectorsFailing && _healthAnswer?.Vectors?.LastFailureAt is { } at
        ? $"Last failed {at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
        : null;

    public ReactiveCommand<Unit, Unit> ApplyCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenSettingsCommand { get; }

    /// Whether the Search tab can be opened in Settings.
    public bool ShowsSettingsLink => StateText is not null && _canOpenSettings;

    /// Without a profile, the support menu offers the search controls directly.
    public bool ShowsInlineSettings => StateText is not null && !_canOpenSettings;

    bool CurrentByMeaning => _current is { Model: not null } or { Provider: LocalEmbeddingProvider.Builtin or LocalEmbeddingProvider.Cohere };

    // A setup run from a terminal can change the setting after this app's last run, which then no longer describes it.
    bool RunDescribesSetting => Running || _settling || Embeddings switch {
        { Configured: true, Builtin: true } => _current is { Provider: LocalEmbeddingProvider.Builtin },
        { Configured: true, Cohere: true }  => _current is { Provider: LocalEmbeddingProvider.Cohere },
        { ConfiguredModel: { } model }      => _current is { Provider: LocalEmbeddingProvider.Ollama } && _current.Model == model,
        { SkipCode: "declined" }            => _current is null or { Provider: LocalEmbeddingProvider.None },
        _                                   => _current?.Provider == _beforeRun?.Provider && _current?.Model == _beforeRun?.Model,
    };

    bool BuiltinNeedsRetry => _current is { Provider: LocalEmbeddingProvider.Builtin } && (_builtinNeedsRetry || _current.Pending);

    bool Differs(LocalEmbeddingChoice choice) => choice.Provider switch {
        LocalEmbeddingProvider.Builtin => _current?.Provider != LocalEmbeddingProvider.Builtin,
        LocalEmbeddingProvider.Cohere  => _current?.Provider != LocalEmbeddingProvider.Cohere,
        LocalEmbeddingProvider.Ollama  => _current?.Model != choice.Model,
        _                              => CurrentByMeaning,
    };

    Task ApplyAsync() {
        if (!CanApply) return Task.CompletedTask;

        _beforeRun = _current;
        return _search.StartAsync(Choice.Choice, _shutdown);
    }

    void OnSettled(LocalInstallOutcome outcome) {
        if (outcome is LocalInstallOutcome.Installed) {
            // The report was about the model this change replaced; the reconnect asks again.
            _healthAnswer = null;
            if (_search.Progress.Embeddings is { Configured: true } or { SkipCode: "declined" }) _builtinNeedsRetry = false;
            _ = ReconnectAsync();
        }
        _settling = true;
        ReadSetting(checkBuiltinModelReady: outcome is LocalInstallOutcome.Installed);
        Refresh();
    }

    void OnUpgradeSettled(LocalUpgradeOutcome outcome) {
        if (outcome is not (LocalUpgradeOutcome.Upgraded or LocalUpgradeOutcome.Failed { Switched: true })) return;
        _builtinNeedsRetry = _upgrade.Progress.Embeddings.Skipped;
        ReadSetting();
        Refresh();
    }

    void ReadSetting(bool checkBuiltinModelReady = true) {
        _read.Disposable = Observable.Start(() => {
                var setting = _readSetting();
                bool? builtinNeedsRetry = setting switch {
                    { Provider: LocalEmbeddingProvider.Builtin, Pending: true } => true,
                    { Provider: LocalEmbeddingProvider.Builtin } when checkBuiltinModelReady => !_builtinModelReady?.Invoke(),
                    { Provider: LocalEmbeddingProvider.Builtin } => null,
                    _ => false,
                };
                return (setting, builtinNeedsRetry);
            }, _readScheduler)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(snapshot => {
                var (setting, builtinNeedsRetry) = snapshot;
                var prefill = !_loaded || setting != _current;
                if (builtinNeedsRetry is { } needsRetry) _builtinNeedsRetry = needsRetry;
                _current = setting;
                _loaded  = true;
                _settling = false;
                // An unchanged setting leaves a choice the user is still making alone.
                if (prefill) Choice.Prefill(setting);
                Refresh();
            }, ex => Console.Error.WriteLine($"kcap app: reading the local search setting failed: {ex.Message}"));
    }

    void LookUpOffer() {
        _offer.Disposable = Observable.FromAsync(_builtinOffer)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(Choice.OfferBuiltin, ex => {
                Console.Error.WriteLine($"kcap app: looking up the built-in search model failed: {ex.Message}");
                Choice.OfferBuiltin(null);
            });

        if (_readIntelligenceVendor is not { } read) return;

        _vendor.Disposable = Observable.FromAsync(read)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(vendor => Choice.OfferCohere(vendor == IntelligenceVendor.Cohere.Id), ex => {
                Console.Error.WriteLine($"kcap app: reading the local server's background intelligence failed: {ex.Message}");
                Choice.OfferCohere(false);
            });
    }

    /// <summary>The search controls are on screen: the built-in offer is looked up and the server's report asked again.</summary>
    public void Shown() {
        _shown = true;
        LookUpOffer();
        ReadHealth();
    }

    void ReadHealth() {
        if (_readHealth is not { } read) return;

        _health.Disposable = Observable.FromAsync(read)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(answer => {
                _healthAnswer = answer;
                Refresh();
            }, ex => Console.Error.WriteLine($"kcap app: reading the local server's embeddings report failed: {ex.Message}"));
    }

    // A changed model restarts the server; the lane would find it on its own backoff.
    async Task ReconnectAsync() {
        try {
            await _reconnect();
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap app: reconnecting to the local server failed: {ex.Message}");
        }
    }

    void Refresh() {
        foreach (var name in Derived) this.RaisePropertyChanged(name);
    }

    public void Dispose() => _disposables.Dispose();
}
