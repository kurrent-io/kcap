using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Acp;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

public class ReportedModelCatalogTests {
    [TempDir] public required TempDir Tmp { get; init; }

    ReportedModelCatalog Catalog() => new(Tmp.PathTo("models"));

    [Test]
    public async Task A_recorded_list_reads_back_as_the_vendors_options() {
        var catalog = Catalog();

        catalog.Record("cursor", [new("composer-2.5[fast=true]", "composer-2.5"), new("claude-opus-5[thinking=true]", "claude-opus-5")]);

        await Assert.That(catalog.Read("cursor")!.SequenceEqual([
            new VendorModelOption("composer-2.5[fast=true]", "composer-2.5"),
            new VendorModelOption("claude-opus-5[thinking=true]", "claude-opus-5"),
        ])).IsTrue();
    }

    [Test]
    public async Task A_model_without_a_name_is_labelled_by_its_id() {
        var catalog = Catalog();

        catalog.Record("kiro", [new("claude-haiku-4.5", null)]);

        await Assert.That(catalog.Read("kiro")!.Single()).IsEqualTo(new VendorModelOption("claude-haiku-4.5", "claude-haiku-4.5"));
    }

    [Test]
    public async Task A_repeated_id_keeps_its_first_entry() {
        var catalog = Catalog();

        catalog.Record("copilot", [new("auto", "Auto"), new("auto", "Auto again")]);

        await Assert.That(catalog.Read("copilot")!.Single()).IsEqualTo(new VendorModelOption("auto", "Auto"));
    }

    [Test]
    public async Task Each_vendor_reads_only_its_own_list() {
        var catalog = Catalog();

        catalog.Record("cursor", [new("composer-2.5", "composer-2.5")]);

        await Assert.That(catalog.Read("copilot")).IsNull();
    }

    /// <summary>A launch that publishes no list (a resumed session, a vendor that omits it) says nothing
    /// about what the vendor offers, so it must not erase the list a previous launch stored.</summary>
    [Test]
    public async Task An_empty_report_keeps_the_stored_list() {
        var catalog = Catalog();
        catalog.Record("cursor", [new("composer-2.5", "composer-2.5")]);

        var written = catalog.Record("cursor", []);

        await Assert.That(written).IsFalse();
        await Assert.That(catalog.Read("cursor")!.Single().Value).IsEqualTo("composer-2.5");
    }

    /// <summary>Every write reads as a catalog change to the daemon's watcher, so an unchanged list
    /// must leave the file untouched.</summary>
    [Test]
    public async Task An_unchanged_report_leaves_the_file_untouched() {
        var catalog = Catalog();
        catalog.Record("cursor", [new("composer-2.5", "composer-2.5")]);
        var before = File.GetLastWriteTimeUtc(catalog.PathFor("cursor"));
        File.SetLastWriteTimeUtc(catalog.PathFor("cursor"), before.AddMinutes(-5));

        var written = catalog.Record("cursor", [new("composer-2.5", "composer-2.5")]);

        await Assert.That(written).IsFalse();
        await Assert.That(File.GetLastWriteTimeUtc(catalog.PathFor("cursor"))).IsEqualTo(before.AddMinutes(-5));
    }

    [Test]
    public async Task A_changed_report_replaces_the_stored_list() {
        var catalog = Catalog();
        catalog.Record("cursor", [new("composer-2.5", "composer-2.5")]);

        var written = catalog.Record("cursor", [new("composer-3", "composer-3")]);

        await Assert.That(written).IsTrue();
        await Assert.That(catalog.Read("cursor")!.Single().Value).IsEqualTo("composer-3");
    }

    [Test]
    public async Task An_unreadable_file_reads_as_no_list() {
        Tmp.CreateFile(["models", "cursor.json"], "{ not json");

        await Assert.That(Catalog().Read("cursor")).IsNull();
    }

    [Test]
    public async Task A_missing_directory_reads_as_no_list() {
        await Assert.That(Catalog().Read("cursor")).IsNull();
    }
}
