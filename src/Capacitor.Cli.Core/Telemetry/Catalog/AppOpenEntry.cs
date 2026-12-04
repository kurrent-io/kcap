namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>What brought the desktop app's main window to the front.</summary>
public enum AppOpenEntry { Launch, Tray, Dock, SecondLaunch, Notification, Menu, UpdateFinished, Other }

public static class AppOpenEntries {
    public static string Wire(this AppOpenEntry entry) => entry switch {
        AppOpenEntry.Launch         => "launch",
        AppOpenEntry.Tray           => "tray",
        AppOpenEntry.Dock           => "dock",
        AppOpenEntry.SecondLaunch   => "second_launch",
        AppOpenEntry.Notification   => "notification",
        AppOpenEntry.Menu           => "menu",
        AppOpenEntry.UpdateFinished => "update_finished",
        _                           => "other",
    };
}
