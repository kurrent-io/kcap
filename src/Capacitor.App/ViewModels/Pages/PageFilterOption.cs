namespace Capacitor.App.ViewModels.Pages;

/// <param name="Key">The value filtered on; null matches everything.</param>
public sealed record PageFilterOption(string? Key, string Label) {
    public static PageFilterOption AnyOwner { get; } = new(null, "Anyone");
    public static PageFilterOption CurrentUser { get; } = new("me", "You");
}
