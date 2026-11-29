using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.Services;

/// The three sources <see cref="SessionModelCatalog.Observe"/> reads, as subjects a test pushes into.
sealed class SessionModelFeeds : IDisposable {
    public BehaviorSubject<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>> Server { get; } = new(ServerVendorModelCatalog.Empty);
    public ReplaySubject<DaemonStatusDto> Local { get; } = new(1);
    public BehaviorSubject<IReadOnlyList<DaemonInfo>> Registry { get; } = new([]);
    public IObservable<SessionModelCatalog> Catalog { get; }

    public SessionModelFeeds() => Catalog = SessionModelCatalog.Observe(Server, Local, Registry);

    public void ServerLists(string vendor, params (string Id, string Label)[] models) =>
        Server.OnNext(new Dictionary<string, IReadOnlyList<ModelChoice>>(StringComparer.OrdinalIgnoreCase) {
            [vendor] = [.. models.Select(m => new ModelChoice(m.Id, m.Label))],
        });

    public void LocalLists(string vendor, params (string Id, string Label)[] models) =>
        Local.OnNext(FakeDaemonClientService.Snap(vendorModels: new() { [vendor] = Options(models) }));

    public static DaemonInfo Daemon(string name, string owner, string vendor, params (string Id, string Label)[] models) => new() {
        Name = name, OwnerUserId = owner, Connected = true,
        VendorModels = new() { [vendor] = [.. models.Select(m => new VendorModelOptionDto { Value = m.Id, Label = m.Label })] },
    };

    public static VendorModelOption[] Options(params (string Id, string Label)[] models) =>
        [.. models.Select(m => new VendorModelOption(m.Id, m.Label))];

    public void Dispose() {
        Server.Dispose();
        Local.Dispose();
        Registry.Dispose();
    }
}
