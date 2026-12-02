using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Locked">The wizard can no longer go back to the edition choice.</param>
/// <param name="Attempt">The attempt's number in this app run, Try again included.</param>
public sealed record SetupLocalInstallFinishedEvent(
        EventResult Result, LocalInstallPlan? Plan, LocalInstallErrorKind? ErrorKind, bool Locked, int Attempt,
        DurationBucket Duration) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_local_install_finished",
        Question: "Does the local install work, and why not?",
        Sources: "desktop",
        Fires: "A local install attempt settles.",
        MustNotFire: "When the app's own quit ended it.",
        Properties: [
            CatalogProperties.Result("Whether the install committed."),
            CatalogProperties.Enum<LocalInstallPlan>("plan", "What a committed install did.", p => p.Wire()),
            CatalogProperties.Enum<LocalInstallErrorKind>("error_kind", "The installer's failure code, or what the app saw instead.", k => k.Wire()),
            CatalogProperties.Bool("locked", "Whether the wizard can no longer go back to the edition choice."),
            new("attempt", PropertyKind.Enum, ["1", "2", "3_plus", "other"], Description: "Which attempt this was in the app run."),
            CatalogProperties.Duration("How long the attempt took."),
        ],
        Volume: "< 3 per wizard run, once per attempt.",
        ReadBy: "Local install health.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject {
            ["result"]          = Result.Wire(),
            ["locked"]          = Locked,
            ["attempt"]         = Attempt <= 1 ? "1" : Attempt == 2 ? "2" : "3_plus",
            ["duration_bucket"] = Duration.Wire(),
        };
        if (Plan is { } plan) props["plan"] = plan.Wire();
        if (ErrorKind is { } kind) props["error_kind"] = kind.Wire();
        return props;
    }
}
