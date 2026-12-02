namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>What a settled local install did: installed fresh, reused an installation, or recovered one.</summary>
public enum LocalInstallPlan { Fresh, Reused, Recovered, Other }

public static class LocalInstallPlans {
    public static LocalInstallPlan From(string plan) => plan switch {
        "fresh"     => LocalInstallPlan.Fresh,
        "reused"    => LocalInstallPlan.Reused,
        "recovered" => LocalInstallPlan.Recovered,
        _           => LocalInstallPlan.Other,
    };

    public static string Wire(this LocalInstallPlan plan) => plan switch {
        LocalInstallPlan.Fresh     => "fresh",
        LocalInstallPlan.Reused    => "reused",
        LocalInstallPlan.Recovered => "recovered",
        _                          => "other",
    };
}
