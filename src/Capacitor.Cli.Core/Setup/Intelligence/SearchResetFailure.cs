namespace Capacitor.Cli.Core.Setup.Intelligence;

/// <summary>Why search by meaning, which embedded through Cohere, was not moved off it when background intelligence
/// left Cohere.</summary>
public enum SearchResetFailure {
    /// <summary>Search still uses Cohere.</summary>
    NotMoved,

    /// <summary>The built-in model could not be looked up, so search still uses Cohere.</summary>
    LookupFailed,

    /// <summary>The search setting changed, but setup did not finish applying it.</summary>
    Unfinished,
}

public static class SearchResetFailureNames {
    public static string Wire(this SearchResetFailure failure) => failure switch {
        SearchResetFailure.LookupFailed => "lookup_failed",
        SearchResetFailure.Unfinished   => "unfinished",
        _                               => "not_moved",
    };

    /// <summary>A kind this release does not know reads as <see cref="SearchResetFailure.NotMoved"/>, the one that
    /// claims least.</summary>
    public static SearchResetFailure Parse(string? wire) => wire switch {
        "lookup_failed" => SearchResetFailure.LookupFailed,
        "unfinished"    => SearchResetFailure.Unfinished,
        _               => SearchResetFailure.NotMoved,
    };
}
