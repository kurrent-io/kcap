using Capacitor.App.ViewModels.Pages;

namespace Capacitor.App.Views.Pages;

/// <param name="StartsGroup">Drawn under a separator: the first choice read from the page's rows, below the fixed ones.</param>
internal sealed record FilterPickerRow(PageFilterOption Choice, bool StartsGroup);
