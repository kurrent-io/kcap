namespace Capacitor.App.ViewModels.Pages;

/// <param name="Key">The value filtered on; null matches everything.</param>
public sealed record PageFilterOption(string? Key, string Label) {
    /// A choice the page always offers, such as "Anyone", listed apart from the ones read from its rows.
    public bool IsFixed { get; init; }

    public static PageFilterOption AnyOwner { get; } = new(null, "Anyone") { IsFixed = true };
    public static PageFilterOption CurrentUser { get; } = new("me", "You") { IsFixed = true };
}
