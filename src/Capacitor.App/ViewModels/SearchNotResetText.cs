using Capacitor.Cli.Core.Setup.Intelligence;

namespace Capacitor.App.ViewModels;

/// <summary>What the app says when an intelligence answer was saved but search by meaning, which embedded through
/// Cohere, was not moved off it. Fixed text: the CLI's detail can hold URLs and exception messages.</summary>
public static class SearchNotResetText {
    public static string For(SearchResetFailure failure) => failure switch {
        SearchResetFailure.LookupFailed =>
            "Saved, but the built-in search model could not be looked up, so search by meaning still uses Cohere and search "
          + "works by keyword only. Check your connection, then choose how search works again",
        SearchResetFailure.Unfinished =>
            "Saved. The search setting changed, but setup did not finish applying it. Choose how search works again to finish",
        _ => "Saved, but search by meaning could not be moved off Cohere, so search works by keyword only. "
           + "Choose how search works again to search by meaning",
    };
}
