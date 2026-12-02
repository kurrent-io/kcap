using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class EventsFileTests {
    /// <summary>Set to <c>1</c> to rewrite <c>docs/telemetry/events.md</c> from the catalog instead of comparing.</summary>
    const string UpdateVariable = "KCAP_UPDATE_EVENTS_FILE";

    [Test]
    public async Task Events_file_matches_the_catalog() {
        var path = Path.Combine(RepoRoot(), "docs", "telemetry", "events.md");
        var rendered = CatalogMarkdown.Render(TelemetryCatalog.Current.Shared, TelemetryCatalog.Current.Events);

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, rendered);
            return;
        }

        await Assert.That(File.Exists(path)).IsTrue().Because($"docs/telemetry/events.md is missing; run with {UpdateVariable}=1 to generate it");
        await Assert.That(Normalize(await File.ReadAllTextAsync(path))).IsEqualTo(Normalize(rendered))
            .Because($"the file is stale; run with {UpdateVariable}=1 to regenerate it");
    }

    static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    static string RepoRoot() {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
            if (File.Exists(Path.Combine(dir.FullName, "Capacitor.slnx"))) return dir.FullName;
        }

        throw new InvalidOperationException("Capacitor.slnx not found above the test output.");
    }
}
