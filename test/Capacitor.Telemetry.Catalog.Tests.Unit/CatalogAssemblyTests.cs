namespace Capacitor.Telemetry.Catalog.Tests.Unit;

public class CatalogAssemblyTests {
    /// <summary>The server references this assembly through the submodule, so it must bring nothing of the CLI with it.</summary>
    [Test]
    public async Task The_catalog_references_only_the_runtime() {
        var references = typeof(TelemetryCatalog).Assembly.GetReferencedAssemblies().Select(a => a.Name!);
        await Assert.That(references.Where(n => !n.StartsWith("System", StringComparison.Ordinal) && n != "netstandard")).IsEmpty();
    }
}
