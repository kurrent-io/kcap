namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Where a user switched usage data.</summary>
public enum UsageDataVia { DesktopSettings, DesktopNotice, Wizard, CliConfig, Other }

public static class UsageDataVias {
    public static string Wire(this UsageDataVia via) => via switch {
        UsageDataVia.DesktopSettings => "desktop_settings",
        UsageDataVia.DesktopNotice   => "desktop_notice",
        UsageDataVia.Wizard          => "wizard",
        UsageDataVia.CliConfig       => "cli_config",
        _                            => "other",
    };
}
