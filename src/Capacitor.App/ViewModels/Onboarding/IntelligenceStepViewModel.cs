using System.ComponentModel;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Setup.Intelligence;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Onboarding;

/// <summary>
/// The local edition's question of who runs the server's background model calls. The local agents offered are the
/// harnesses ticked on the Harnesses page that the machine can run headless, by a connected daemon's own list, else a
/// probe of this machine. Next posts the answer through the CLI and holds the page on a refusal or an unreachable
/// server; not now stores nothing, so coming back through setup never clears an earlier answer.
/// </summary>
public sealed class IntelligenceStepViewModel : ReactiveObject, IWizardStep, IImportIntelligence {
    const string Purpose = "kcap titles your sessions, says what each one achieved and runs evals in the background. ";

    public const string Explanation =
        Purpose + "Choose what runs those model calls: your own coding agent on this machine, or a provider with your API key.";

    /// Only the harnesses that run the server's headless prompts can serve here; Copilot and Cursor cannot.
    public const string ProviderOnlyExplanation =
        Purpose + "Choose a provider with your API key to run those model calls. Of coding agents, only Claude Code, Codex, Pi and OpenCode can run them.";

    readonly IKcapCli                                    _cli;
    readonly Action<Action>                              _post;
    readonly Func<bool>                                  _onLocalPath;
    readonly Func<IReadOnlyList<HarnessId>>              _ticked;
    readonly Func<CancellationToken, Task<string[]>>     _headless;

    (IntelligenceAnswer Answer, string? Model, string? Key, string? BaseUrl)? _sent;

    (IntelligenceAnswer Answer, string? Model, string? Key, string? BaseUrl)? _noted;
    string[]?                         _headlessRead;
    string                            _offeredFor = "";

    public IntelligenceStepViewModel(
            IKcapCli cli, Action<Action> post, Func<bool> onLocalPath, Func<IReadOnlyList<HarnessId>> ticked,
            Func<CancellationToken, Task<string[]>> headless) {
        _cli         = cli;
        _post        = post;
        _onLocalPath = onLocalPath;
        _ticked      = ticked;
        _headless    = headless;
    }

    public WizardStepId Id          => WizardStepId.Intelligence;
    public string       Title       => "Who runs background intelligence?";
    public string       Eyebrow     => "Background intelligence";
    public string?      Lede        => _headlessRead is null || Options.Any(o => o.IsLocalAgent) ? Explanation : ProviderOnlyExplanation;
    public bool         Applicable  => true;
    public bool         PassThrough => !_onLocalPath();
    public string       SkipLabel   => "Not now";
    public string?      NextLabel   => Busy ? "Checking…" : null;

    public bool Satisfied => Applied is not null;

    /// <summary>What the server applied, for the Import page; null when nothing was.</summary>
    public IntelligenceSetupResponse? Applied {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Satisfied));
        }
    }

    public IReadOnlyList<IntelligenceOption> Options {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    /// <summary>The page's harness read, done once it completes.</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    public bool IsLoading {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanContinue));
        }
    }

    IntelligenceOption? Selected => Options.FirstOrDefault(o => o.IsSelected);

    public bool ProviderSelected => Selected?.Token == IntelligenceOption.ProviderToken;

    public IReadOnlyList<IntelligenceVendor> Vendors => IntelligenceVendor.All;

    public IntelligenceVendor SelectedVendor {
        get;
        set {
            if (value == field) return;
            this.RaiseAndSetIfChanged(ref field, value);
            Model   = value.DefaultModel;
            ApiKey  = "";
            BaseUrl = "";
            this.RaisePropertyChanged(nameof(KeyHint));
            this.RaisePropertyChanged(nameof(OffersBaseUrl));
            this.RaisePropertyChanged(nameof(BaseUrlDetail));
        }
    } = IntelligenceVendor.Anthropic;

    public string Model {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = IntelligenceVendor.Anthropic.DefaultModel;

    public string ApiKey {
        get;
        set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanContinue));
        }
    } = "";

    public bool OffersBaseUrl => SelectedVendor.OnPremises;

    /// <summary>The vendor's own endpoint, blank for its hosted API; one there makes the key optional.</summary>
    public string BaseUrl {
        get;
        set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(KeyHint));
            this.RaisePropertyChanged(nameof(CanContinue));
        }
    } = "";

    public static string BaseUrlHint(IntelligenceVendor vendor) =>
        $"Leave blank for {vendor.Label}'s hosted API, or give your own {vendor.Label} endpoint, such as https://cohere.internal";

    public string BaseUrlDetail => BaseUrlHint(SelectedVendor);

    bool OnPremises => SelectedVendor.OnPremises && !string.IsNullOrWhiteSpace(BaseUrl);

    public string KeyHint => OnPremises
        ? $"Optional for your own endpoint. The local server stores it and sends it only to {BaseUrl.Trim()}."
        : $"Your {SelectedVendor.Label} API key. The local server stores it and sends it only to {SelectedVendor.Label}.";

    public string? Error {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Busy {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(NextLabel));
            this.RaisePropertyChanged(nameof(CanContinue));
        }
    }

    public bool CanContinue => !Busy && !IsLoading && (!ProviderSelected || OnPremises || !string.IsNullOrWhiteSpace(ApiKey));

    public Task OnEnterAsync(CancellationToken ct) {
        if (!_onLocalPath() || IsLoading) return Task.CompletedTask;

        if (_headlessRead is { } read) {
            if (TickedKey() != _offeredFor) Offer(read);

            return Task.CompletedTask;
        }

        IsLoading = true;
        Loading   = LoadAsync(ct);

        return Task.CompletedTask;
    }

    async Task LoadAsync(CancellationToken ct) {
        string[] headless;
        try {
            headless = await _headless(ct).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            return;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: headless harness read failed: {ex.Message}");
            headless = [];
        }

        _post(() => {
            _headlessRead = headless;
            Offer(headless);
        });
    }

    string TickedKey() => string.Join(',', _ticked().Select(id => id.VendorId).Order(StringComparer.OrdinalIgnoreCase));

    /// The Harnesses page can change between visits, so the agents are offered again from its ticks, keeping a choice
    /// that is still on offer.
    void Offer(string[] headless) {
        var ticked   = _ticked().Select(id => id.VendorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var agents   = headless.Where(ticked.Contains).Select(IntelligenceOption.LocalAgent);
        var previous = Selected?.Token;

        foreach (var old in Options) old.PropertyChanged -= OnOptionChanged;

        List<IntelligenceOption> options = [.. agents, IntelligenceOption.Provider(), IntelligenceOption.NotNow()];
        if (options.FirstOrDefault(o => o.Token == previous) is { } kept) kept.IsSelected = true;
        else if (options[0].IsLocalAgent) options[0].IsSelected = true;
        else options[^1].IsSelected = true;

        foreach (var option in options) {
            option.PropertyChanged += OnOptionChanged;
        }

        _offeredFor = TickedKey();
        Options     = options;
        IsLoading = false;
        this.RaisePropertyChanged(nameof(Lede));
        this.RaisePropertyChanged(nameof(ProviderSelected));
    }

    void OnOptionChanged(object? sender, PropertyChangedEventArgs e) {
        if (e.PropertyName != nameof(IntelligenceOption.IsSelected) || sender is not IntelligenceOption { IsSelected: true } picked) return;

        foreach (var other in Options.Where(o => o != picked)) other.IsSelected = false;
        Error = null;
        this.RaisePropertyChanged(nameof(ProviderSelected));
        this.RaisePropertyChanged(nameof(CanContinue));
    }

    public async Task<bool> CanLeaveAsync(WizardNavigation direction, CancellationToken ct) {
        if (direction != WizardNavigation.Next || !_onLocalPath()) return true;
        if (Busy || IsLoading) return false;

        if (Selected is not { } selected || selected.Token == IntelligenceAnswer.NoneToken) return true;

        var answer = selected.IsLocalAgent ? IntelligenceAnswer.LocalAgent(selected.Token) : IntelligenceAnswer.Provider(SelectedVendor);
        var model  = answer.Vendor is { } vendor && Model.Trim() is { Length: > 0 } typed && typed != vendor.DefaultModel ? typed : null;
        var key    = answer.Vendor is null ? null : ApiKey.Trim();
        var url    = answer.Vendor is { OnPremises: true } && BaseUrl.Trim() is { Length: > 0 } given ? given : null;

        // The answer shown with a search note is already stored, so the next Next goes on without sending it again.
        if (_noted is { } noted && noted == (answer, model, key, url)) {
            _noted = null;
            return true;
        }

        return await SendAsync(answer, model, key, url, null, ct).ConfigureAwait(true);
    }

    public async Task<IntelligenceSetupOutcome?> ApplyImportOutcomesAsync(bool importOutcomes, CancellationToken ct) {
        if (_sent is not { } sent) return null;

        var outcome = await _cli.LocalIntelligenceAsync(sent.Answer, sent.Model, sent.Key, sent.BaseUrl, importOutcomes, ct).ConfigureAwait(false);
        if (outcome is IntelligenceSetupOutcome.Applied { Response: var applied }) _post(() => Applied = applied);

        return outcome;
    }

    async Task<bool> SendAsync(IntelligenceAnswer answer, string? model, string? key, string? baseUrl, bool? importOutcomes, CancellationToken ct) {
        Busy   = true;
        Error  = null;
        _noted = null;

        try {
            switch (await _cli.LocalIntelligenceAsync(answer, model, key, baseUrl, importOutcomes, ct).ConfigureAwait(true)) {
                case IntelligenceSetupOutcome.Applied { Response: var applied, SearchNotReset: var searchNotReset }:
                    _sent   = (answer, model, key, baseUrl);
                    Applied = applied;
                    if (searchNotReset is null) return true;

                    Error  = SearchNotResetText.For(searchNotReset);
                    _noted = _sent;
                    return false;
                case IntelligenceSetupOutcome.Refused { Error: var code }:
                    Error = IntelligenceRefusals.Describe(code);
                    return false;
                case IntelligenceSetupOutcome.Failed { Problem: var problem }:
                    Error = $"Could not reach the local server: {problem}";
                    return false;
                default:
                    return false;
            }
        } finally {
            Busy = false;
        }
    }
}
