using System.Globalization;
using Capacitor.Cli.Core.WorkItems;

namespace Capacitor.App.ViewModels;

/// The session sections' server-derived facts in words, matching the web's session figures.
public static class SessionFactText {
    public const string Unknown = "Unknown";

    /// "10 Nov 2026, 14:32" in the viewer's zone.
    public static string Timestamp(DateTimeOffset? at, TimeZoneInfo zone) =>
        at is { } value ? TimeZoneInfo.ConvertTime(value, zone).ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture) : Unknown;

    /// "12.3k in · 4.5k out": cache reads and writes are left out, they dwarf the real traffic.
    public static string Tokens(SessionStatsDto? stats) =>
        stats is { TokenUsageByModel: { Count: > 0 } usage }
            ? $"{Count(usage.Sum(t => t.InputTokens))} in · {Count(usage.Sum(t => t.OutputTokens))} out"
            : Unknown;

    /// Input and output together, the figure the usage card leads with.
    public static string TokenTotal(SessionStatsDto? stats) =>
        stats is { TokenUsageByModel: { Count: > 0 } usage }
            ? Count(usage.Sum(t => t.InputTokens + t.OutputTokens))
            : Unknown;

    /// An estimate from list prices; the surfaces showing it say so.
    public static string Cost(SessionStatsDto? stats) =>
        stats?.EstimatedCostUsd is { } usd ? "$" + usd.ToString("0.00", CultureInfo.InvariantCulture) : Unknown;

    public static double? CurrentContextPercent(SessionStatsDto? stats) =>
        stats?.CurrentContextPercent
        ?? (stats is { CurrentContextTokens: > 0, CurrentContextWindow: > 0 }
            ? 100.0 * stats.CurrentContextTokens.Value / stats.CurrentContextWindow.Value
            : null);

    /// Who sees the session.
    public static string SessionSharing(SessionSummaryDto summary) =>
        Audience(summary.Visibility ?? DefaultAudience(summary.DefaultVisibility));

    public static string AgentSharing(string? visibility) => visibility is null ? Unknown : Audience(visibility);

    internal static string Count(long value) =>
        value >= 1_000_000 ? (value / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : value >= 1000    ? (value / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : value.ToString(CultureInfo.InvariantCulture);

    // Must match the server's reading of a session with no audience override.
    static string DefaultAudience(string? defaultVisibility) => defaultVisibility switch {
        "private" or "prestart"          => "none",
        "public" or "org_public" or null => "org",
        "project"                        => "project",
        _                                => "none",
    };

    static string Audience(string visibility) => visibility switch {
        "none"    => "Private",
        "org"     => "Org members",
        "scoped"  => "People & teams",
        "project" => "Project members",
        "public"  => "Public link",
        _         => visibility,
    };
}
