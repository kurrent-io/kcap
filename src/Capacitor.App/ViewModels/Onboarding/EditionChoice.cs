using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.App.ViewModels.Onboarding;

/// The first screen's answer. ExistingWorkspace is not an edition, but it is the funnel's third branch.
public enum EditionChoice { Local, Cloud, ExistingWorkspace }

public static class EditionChoiceExtensions {
    public static SetupEditionChoice Telemetry(this EditionChoice choice) => choice switch {
        EditionChoice.Local => SetupEditionChoice.Local,
        EditionChoice.Cloud => SetupEditionChoice.Cloud,
        _                   => SetupEditionChoice.ExistingWorkspace,
    };
}
