namespace Capacitor.App.ViewModels.Composer;

/// The row a command query shows when the coding tool could not list its commands. Picking it inserts nothing.
public sealed class CommandsUnlisted {
    public static CommandsUnlisted Row { get; } = new();

    CommandsUnlisted() { }
}
