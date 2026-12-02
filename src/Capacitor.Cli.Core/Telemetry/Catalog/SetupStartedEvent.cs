using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>The desktop wizard carries none of the entry conditions, which only <c>kcap setup</c> has.</summary>
public sealed record SetupStartedEvent(bool? HasExistingProfile, bool? ServerUrlProvided, bool? NoPrompt) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_started",
        Question: "How many start setup, and from what state?",
        Sources: "cli, desktop",
        Fires: "`kcap setup` begins; the desktop wizard opens.",
        MustNotFire: "For `kcap login`; again on Back.",
        Properties: [
            CatalogProperties.Bool("has_existing_profile", "Whether a profile was already configured (cli)."),
            CatalogProperties.Bool("server_url_provided", "Whether the server was named on the command line (cli)."),
            CatalogProperties.Bool("no_prompt", "Whether the run may ask nothing (cli)."),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Install and setup funnel.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject();
        if (HasExistingProfile is { } existing) props["has_existing_profile"] = existing;
        if (ServerUrlProvided is { } provided) props["server_url_provided"] = provided;
        if (NoPrompt is { } noPrompt) props["no_prompt"] = noPrompt;
        return props;
    }
}
