namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>How the user reached an action.</summary>
public enum ActionVia { Keyboard, Button, Menu }

public static class ActionVias {
    public static string Wire(this ActionVia via) => via switch {
        ActionVia.Keyboard => "keyboard",
        ActionVia.Button   => "button",
        _                  => "menu",
    };
}
