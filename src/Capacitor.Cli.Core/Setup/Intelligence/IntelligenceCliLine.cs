using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Setup.Intelligence;

/// <summary>The one line <c>kcap local intelligence --json</c> prints, which the desktop app reads: an applied answer's
/// fields, or <see cref="Settings"/> for a status read or a preference write. Null members are left out.</summary>
/// <param name="Search">What an answer moving off Cohere put search back to, <c>builtin</c> or <c>keyword</c>, when search
/// by meaning embedded through Cohere.</param>
/// <param name="SearchError">Why search could not be put back: the detail, for a terminal or a log.</param>
/// <param name="SearchErrorKind">The <see cref="SearchResetFailure"/> behind <paramref name="SearchError"/>, as its wire name.</param>
public sealed record IntelligenceCliLine(
    bool Ok, string? Mode = null, string? Harness = null, string? Vendor = null, bool? ImportOutcomes = null,
    int? BacklogSessionTouchesPerDay = null, IReadOnlyList<string>? Resolving = null, string? Error = null,
    IntelligenceSettings? Settings = null, string? Search = null, string? SearchError = null,
    string? SearchErrorKind = null) {
    public static IntelligenceCliLine From(IntelligenceSetupResponse r) =>
        new(true, r.Mode, r.Harness, r.Vendor, r.ImportOutcomes, r.BacklogSessionTouchesPerDay, r.Resolving);

    /// <summary>The applied answer, or null for a refusal or a line missing what an applied one carries.</summary>
    [JsonIgnore]
    public IntelligenceSetupResponse? Applied =>
        Ok && Mode is not null && ImportOutcomes is { } outcomes && BacklogSessionTouchesPerDay is { } perDay && Resolving is not null
            ? new(Mode, Harness, Vendor, outcomes, perDay, Resolving)
            : null;

    public static IntelligenceCliLine From(IntelligenceSettings settings) => new(true, Settings: settings);

    /// <summary>The settings a read or a preference write answered, or null for a refusal or a line without them.</summary>
    [JsonIgnore]
    public IntelligenceSettings? ReadSettings => Ok && Settings is { Mode: not null, Resolving: not null } settings ? settings : null;
}
