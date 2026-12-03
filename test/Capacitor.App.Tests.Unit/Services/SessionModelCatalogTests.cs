using Capacitor.App.Services;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.Services;

public class SessionModelCatalogTests {
    const string Fast = "composer-2.5[fast=true]";

    static SessionModelCatalog Latest(SessionModelFeeds feeds) {
        SessionModelCatalog? latest = null;
        using var subscription = feeds.Catalog.Subscribe(catalog => latest = catalog);
        return latest!;
    }

    [Test]
    public async Task A_local_session_reads_the_local_daemon_catalog_over_the_server_one() {
        using var feeds = new SessionModelFeeds();
        feeds.ServerLists("cursor", ("composer-2.5", "Server Composer"));
        feeds.LocalLists("cursor", ("composer-2.5", "Composer 2.5"));

        var catalog = Latest(feeds);

        await Assert.That(catalog.LabelFor(ModelHost.Local, "cursor", Fast, null)).IsEqualTo("Composer 2.5 (fast=true)");
        await Assert.That(catalog.LabelFor(ModelHost.Unknown, "cursor", Fast, null)).IsEqualTo("Server Composer (fast=true)");
    }

    /// <summary>A daemon name is unique only per owner, so another owner's daemon of the same name lends
    /// nothing.</summary>
    [Test]
    public async Task A_remote_session_reads_its_own_daemon_catalog_by_owner_and_name() {
        using var feeds = new SessionModelFeeds();
        feeds.Registry.OnNext([
            SessionModelFeeds.Daemon("box", "u2", "cursor", ("composer-2.5", "Someone else's")),
            SessionModelFeeds.Daemon("box", "u1", "cursor", ("composer-2.5", "Composer 2.5")),
        ]);

        var catalog = Latest(feeds);

        await Assert.That(catalog.LabelFor(new ModelHost(false, "box", "u1"), "cursor", Fast, null)).IsEqualTo("Composer 2.5 (fast=true)");
        await Assert.That(catalog.LabelFor(new ModelHost(false, "box", "u3"), "cursor", Fast, null)).IsEqualTo(Fast);
        await Assert.That(catalog.LabelFor(ModelHost.Local, "cursor", Fast, null)).IsEqualTo(Fast);
    }

    [Test]
    public async Task An_account_list_stands_in_for_its_vendor_entry() {
        using var feeds = new SessionModelFeeds();
        feeds.Local.OnNext(FakeDaemonClientService.Snap(
            vendorModels: new() { ["cursor"] = SessionModelFeeds.Options(("composer-2.5", "Composer 2.5")) },
            vendorModelsByAccount: new() { ["acc1"] = SessionModelFeeds.Options(("composer-2.5", "Composer 2.5 · team")) }));

        var catalog = Latest(feeds);

        await Assert.That(catalog.LabelFor(ModelHost.Local, "cursor", "composer-2.5", "acc1")).IsEqualTo("Composer 2.5 · team");
        await Assert.That(catalog.LabelFor(ModelHost.Local, "cursor", "composer-2.5", "acc2")).IsEqualTo("Composer 2.5");
    }

    [Test]
    public async Task A_catalog_that_arrives_later_is_published_as_a_new_one() {
        using var feeds = new SessionModelFeeds();
        var labels = new List<string>();
        using var subscription = feeds.Catalog.Subscribe(catalog => labels.Add(catalog.LabelFor(ModelHost.Local, "cursor", Fast, null)));

        feeds.LocalLists("cursor", ("composer-2.5", "Composer 2.5"));

        await Assert.That(labels).IsEquivalentTo(new[] { Fast, "Composer 2.5 (fast=true)" });
    }

    [Test]
    public async Task A_row_names_its_machine_only_when_it_carries_one() {
        var remote = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "a1", Status = "running", DaemonName = "box", OwnerUserId = "u1", Vendor = "cursor", Model = Fast,
        });
        var attached = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "a2", Status = "running", DaemonName = "box", OwnerUserId = "u1", Vendor = "cursor", Attached = true,
        });

        await Assert.That(ModelHost.Of(remote)).IsEqualTo(new ModelHost(false, "box", "u1"));
        await Assert.That(ModelHost.Of(attached)).IsEqualTo(ModelHost.Unknown);
        await Assert.That(SessionModelCatalog.Empty.LabelFor(remote)).IsEqualTo(Fast);
        await Assert.That(SessionModelCatalog.Empty.LabelFor(remote with { Model = null })).IsNull();
    }
}
