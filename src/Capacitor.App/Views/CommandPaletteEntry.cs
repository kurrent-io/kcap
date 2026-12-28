using System.Windows.Input;
using Avalonia.Controls;
using Lucide.Avalonia;

namespace Capacitor.App.Views;

internal sealed record CommandPaletteEntry(
        string Scope, string? Label, LucideIconKind Icon, ICommand Command, string? Shortcut = null, Button? Source = null,
        bool OpensInBrowser = false) {
    public string Title => Label ?? Source?.Content as string ?? "";
    public object? Parameter => Source?.CommandParameter;

    public bool IsAvailable => (Source is null || (Source.IsEffectivelyVisible && Source.IsEffectivelyEnabled
        && ReferenceEquals(Source.Command, Command))) && Command.CanExecute(Parameter);
}
