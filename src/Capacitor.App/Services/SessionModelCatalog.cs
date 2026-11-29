using System.Collections.Frozen;
using System.Reactive.Linq;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using Catalog = System.Collections.Generic.IReadOnlyDictionary<string, System.Collections.Generic.IReadOnlyList<Capacitor.App.Services.ModelChoice>>;
using MachineCatalog = (
    System.Collections.Generic.IReadOnlyDictionary<string, System.Collections.Generic.IReadOnlyList<Capacitor.App.Services.ModelChoice>> Merged,
    System.Collections.Generic.IReadOnlyDictionary<string, System.Collections.Generic.IReadOnlyList<Capacitor.App.Services.ModelChoice>>? ByAccount);

namespace Capacitor.App.Services;

/// The catalogs a running session's model label resolves against: each machine's own list merged over
/// the server's, by the launcher's rule, and the server's alone for a machine the app cannot name.
/// Immutable; <see cref="Observe"/> publishes a new one whenever a source changes, so a label resolved
/// before its catalog arrived resolves again when it does.
public sealed class SessionModelCatalog {
    public static readonly SessionModelCatalog Empty = new(ServerVendorModelCatalog.Empty, (null, null), []);

    readonly Catalog _server;
    readonly MachineCatalog _local;
    readonly FrozenDictionary<(string Owner, string Name), MachineCatalog> _remote;

    SessionModelCatalog(Catalog server, (Catalog? Models, Catalog? ByAccount) local, IReadOnlyList<DaemonInfo> registry) {
        _server = HomeViewModel.MergeCatalogs(null, server);
        _local = (HomeViewModel.MergeCatalogs(local.Models, server), local.ByAccount);
        var remote = new Dictionary<(string, string), MachineCatalog>();
        foreach (var daemon in registry) {
            if (daemon.OwnerUserId is not { } owner) continue;
            remote.TryAdd((owner, daemon.Name), (
                HomeViewModel.MergeCatalogs(VendorModelMaps.FromRegistry(daemon.VendorModels), server),
                VendorModelMaps.FromRegistry(daemon.VendorModelsByAccount)));
        }
        _remote = remote.ToFrozenDictionary();
    }

    /// The local daemon's snapshots replay nothing until its first one, so they start empty; the server
    /// catalog and the registry always hold a current value.
    public static IObservable<SessionModelCatalog> Observe(
            IObservable<Catalog> server, IObservable<DaemonStatusDto> local, IObservable<IReadOnlyList<DaemonInfo>> registry) =>
        server.CombineLatest(
                local.Select(s => (Models: VendorModelMaps.FromStatus(s.Daemon.VendorModels), ByAccount: VendorModelMaps.FromStatus(s.Daemon.VendorModelsByAccount)))
                    .StartWith((Models: null, ByAccount: null)),
                registry,
                (s, l, r) => new SessionModelCatalog(s, l, r))
            .Replay(1).RefCount();

    /// Null when the row reports no model.
    public string? LabelFor(AgentRow row) =>
        row.Model is { Length: > 0 } model ? LabelFor(ModelHost.Of(row), row.Vendor, model, row.AccountId) : null;

    /// The account's own list stands in for its vendor's entry where the machine has one, as at launch.
    public string LabelFor(ModelHost host, string vendor, string? model, string? accountId) {
        var machine = host.IsLocal ? _local
            : host is { DaemonName: { } name, OwnerUserId: { } owner } && _remote.TryGetValue((owner, name), out var found) ? found
            : (_server, null);
        var listed = accountId is { } id && machine.ByAccount?.TryGetValue(id, out var account) == true ? account
            : machine.Merged.GetValueOrDefault(vendor);
        return HostedHarnessCatalog.ModelLabelFor(vendor, model ?? "", listed);
    }
}
