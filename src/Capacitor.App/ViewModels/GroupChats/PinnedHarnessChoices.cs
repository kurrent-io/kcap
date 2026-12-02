using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The harness, model and effort chips for an agent joining a group, over the vendors of the daemon the group is pinned
/// to. A group's agents run under the group's own policy, so no account, permission or posture is chosen here.
public abstract class PinnedHarnessChoices : ReactiveObject, ILaunchChoices, IDisposable {
    protected CompositeDisposable Disposables { get; } = new();

    protected PinnedHarnessChoices(IObservable<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>> modelCatalog) {
        Harnesses = HostedHarnessCatalog.Build(null);
        modelCatalog.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(catalog => {
                _serverCatalog = catalog;
                EffectiveModelCatalog = HomeViewModel.MergeCatalogs(_machineCatalog, catalog);
            }).DisposeWith(Disposables);
        RetryAccountsCommand = ReactiveCommand.Create(() => { });
        Disposables.Add(RetryAccountsCommand);
    }

    /// The pinned daemon's name, for the hover text of a harness it does not offer; empty while unknown.
    protected abstract string DaemonName { get; }

    /// A vendor the first choice passes over while another is offered.
    protected abstract string? PassedOverVendor { get; }

    /// The selection or the offered harnesses changed.
    protected abstract void ChoicesChanged();

    IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>> _serverCatalog = FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty;
    IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>? _machineCatalog;

    /// The pinned daemon's own models, checked against what its account can launch: they replace the server's list for each
    /// vendor they name. Null for a daemon that advertises none.
    protected void OfferModels(IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>? machine) {
        _machineCatalog = machine;
        EffectiveModelCatalog = HomeViewModel.MergeCatalogs(machine, _serverCatalog);
    }

    /// null = a daemon that predates the list, which offers every harness.
    protected void Offer(string[]? vendors) {
        Harnesses = HostedHarnessCatalog.Build(vendors);
        Revalidate();
    }

    protected string LabelOf(string vendor) => HostedHarnessCatalog.LabelFor(Harnesses, vendor);

    /// The chosen harness stays while the daemon offers it; otherwise the first offered one besides the passed-over one.
    protected void Revalidate() {
        if (!Harnesses.Any(h => h.Available && string.Equals(h.Vendor, SelectedVendor, StringComparison.OrdinalIgnoreCase))) {
            var passedOver = PassedOverVendor;
            var next = Harnesses.FirstOrDefault(h => h.Available && !string.Equals(h.Vendor, passedOver, StringComparison.OrdinalIgnoreCase))
                ?? Harnesses.FirstOrDefault(h => h.Available);
            SetVendor(next?.Vendor ?? HomeViewModel.DefaultVendor);
        }
        ChoicesChanged();
    }

    void SetVendor(string vendor) {
        if (!string.Equals(vendor, SelectedVendor, StringComparison.OrdinalIgnoreCase)) SelectedModel = "";
        SelectedVendor = vendor;
    }

    public IReadOnlyList<HarnessOption> Harnesses {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string SelectedVendor {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string SelectedModel {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>> EffectiveModelCatalog {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty;

    public IReadOnlyList<ModelChoice> ModelChoicesFor(string vendor) =>
        EffectiveModelCatalog.TryGetValue(vendor, out var models) ? models : HostedHarnessCatalog.ModelChoicesFor(vendor);

    public Task ChooseHarnessAsync(string vendor) {
        SetVendor(vendor);
        ChoicesChanged();
        return Task.CompletedTask;
    }

    public string? UnavailableHarnessTip(HarnessOption harness) =>
        harness.Available ? null : HomeViewModel.HarnessUnavailableReason(harness.Label, DaemonName.Length > 0 ? DaemonName : null);

    public string? SelectedEffort {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string SelectedPermissionMode {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = HomeViewModel.DefaultPermissionMode;

    public Task ChoosePermissionModeAsync(string mode) => Task.CompletedTask;

    public string SelectedCodexSandbox {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = HostedHarnessCatalog.DefaultCodexSandbox;

    public string SelectedCodexApproval {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = HostedHarnessCatalog.DefaultCodexApproval;

    public bool AccountSection => false;
    public IReadOnlyList<AccountChoice> AccountRows => [];
    public string? SelectedAccountLabel => null;
    public string? AccountPendingText => null;
    public bool AccountRetryVisible => false;
    public IReadOnlyDictionary<string, AccountUsageView> AccountUsageById => FrozenDictionary<string, AccountUsageView>.Empty;
    public Task PickAccountAsync(string? accountId) => Task.CompletedTask;
    public ReactiveCommand<Unit, Unit> RetryAccountsCommand { get; }

    public void Dispose() {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) {
        if (disposing) Disposables.Dispose();
    }
}
