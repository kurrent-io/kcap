namespace Capacitor.App.ViewModels;

/// <summary>What the app says when an intelligence answer was saved but search by meaning, which embedded through
/// Cohere, could not be moved off it.</summary>
public static class SearchNotResetText {
    public static string For(string reason) =>
        $"Saved. Search by meaning still uses Cohere, so search works by keyword only: {reason.TrimEnd().TrimEnd('.')}. "
      + "Choose how search works again to search by meaning";
}
