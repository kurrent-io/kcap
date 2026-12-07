using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class EngineModelCatalogTests {
    static readonly IReadOnlyList<(string Label, string ModelId)> Catalog = [
        ("Gemini 4 Carbon (Medium)", "M_CARBON_MEDIUM"),
        ("Gemini 4 Carbon (High)", "M_CARBON_HIGH"),
        ("Gemini 4 Carbon (Low)", "M_CARBON_LOW"),
        ("Gemini 4 Neon (XHigh)", "M_NEON_XHIGH"),
        ("Gemini 4 Neon (High)", "M_NEON_HIGH"),
        ("Orchestrator", "M_ORCHESTRATOR")
    ];

    /// <summary>Every row of <c>agy models</c> on a machine with the app installed: a slug that differs from agy's would
    /// make the same <c>--model</c> pick mean different things on the two routes.</summary>
    [Test]
    [Arguments("Gemini 4 Carbon (Medium)", "gemini-4-carbon-medium")]
    [Arguments("Gemini 4 Carbon (High)", "gemini-4-carbon-high")]
    [Arguments("Gemini 4 Carbon (Low)", "gemini-4-carbon-low")]
    [Arguments("Gemini 4 Neon (High)", "gemini-4-neon-high")]
    [Arguments("Gemini 4 Neon (XHigh)", "gemini-4-neon-xhigh")]
    [Arguments("Gemini 4 Neon (Medium)", "gemini-4-neon-medium")]
    [Arguments("Gemini 4 Neon (Low)", "gemini-4-neon-low")]
    [Arguments("Gemini 4 Hydrogen (High)", "gemini-4-hydrogen-high")]
    [Arguments("Gemini 4 Hydrogen (Medium)", "gemini-4-hydrogen-medium")]
    [Arguments("Gemini 4 Hydrogen (Low)", "gemini-4-hydrogen-low")]
    [Arguments("Gemini 4 Argon (Medium)", "gemini-4-argon-medium")]
    [Arguments("Gemini 4 Argon (High)", "gemini-4-argon-high")]
    [Arguments("Gemini 4 Argon (Low)", "gemini-4-argon-low")]
    [Arguments("Gemini 3.8 Flash (Medium)", "gemini-3.8-flash-medium")]
    [Arguments("Gemini 3.8 Flash (High)", "gemini-3.8-flash-high")]
    [Arguments("Gemini 3.8 Flash (Low)", "gemini-3.8-flash-low")]
    [Arguments("Gemini 3.7 Flash (Medium)", "gemini-3.7-flash-medium")]
    [Arguments("Gemini 3.7 Flash (High)", "gemini-3.7-flash-high")]
    [Arguments("Gemini 3.7 Flash (Low)", "gemini-3.7-flash-low")]
    [Arguments("Gemini 3.6 Flash (Medium)", "gemini-3.6-flash-medium")]
    [Arguments("Gemini 3.6 Flash (High)", "gemini-3.6-flash-high")]
    [Arguments("Gemini 3.6 Flash (Low)", "gemini-3.6-flash-low")]
    [Arguments("Gemini 3.1 Pro (Low)", "gemini-3.1-pro-low")]
    [Arguments("Gemini 3.1 Pro (High)", "gemini-3.1-pro-high")]
    [Arguments("Orchestrator", "gemini-pro-orchestrator")]
    public async Task SlugFor_matches_agy_models_output(string label, string slug) =>
        await Assert.That(EngineModelCatalog.SlugFor(label)).IsEqualTo(slug);

    [Test]
    [Arguments("gemini-4-carbon-medium", null, "M_CARBON_MEDIUM")]
    [Arguments("gemini-4-carbon-medium", "", "M_CARBON_MEDIUM")]
    [Arguments("gemini-4-carbon-medium", "high", "M_CARBON_HIGH")]
    [Arguments("gemini-4-carbon-high", "LOW", "M_CARBON_LOW")]
    [Arguments("gemini-4-carbon-low", "low", "M_CARBON_LOW")]
    [Arguments("gemini-4-carbon", "high", "M_CARBON_HIGH")]
    [Arguments("gemini-4-neon-high", "xhigh", "M_NEON_XHIGH")]
    [Arguments("gemini-4-neon-high", "medium", "M_NEON_HIGH")]
    [Arguments("gemini-pro-orchestrator", "high", "M_ORCHESTRATOR")]
    public async Task Effort_picks_the_variant(string slug, string? effort, string expected) =>
        await Assert.That(EngineModelCatalog.ModelIdFor(Catalog, slug, effort)).IsEqualTo(expected);

    [Test]
    [Arguments("gemini-9-ultra", null)]
    [Arguments("gemini-4-carbon", null)]
    [Arguments("gemini-4-carbon", "xhigh")]
    public async Task An_unknown_slug_has_no_model(string slug, string? effort) =>
        await Assert.That(EngineModelCatalog.ModelIdFor(Catalog, slug, effort)).IsNull();
}
