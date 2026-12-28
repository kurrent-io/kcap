using System.Globalization;
using Capacitor.Cli.Core.WorkItems;

namespace Capacitor.App.ViewModels;

/// How full the session's context window is, in the words and fractions the usage gauge draws.
/// <see cref="Fraction"/> is null while a compaction waits for its next reading: the amount is
/// unknown then, not zero. <see cref="PeakFraction"/> is set only when the peak sits clearly above
/// the reading shown, which only a compaction causes.
public sealed record ContextGaugeReading(
    double?   Fraction,
    double?   PeakFraction,
    string    PercentText,
    string    Heading,
    string    Detail,
    string?   Note,
    UsageTone Tone
) {
    const string CurrentHeading = "Context window";
    const string PeakHeading    = "Peak context";

    public string Description =>
        Note is null ? $"{Heading} {PercentText}, {Detail}" : $"{Heading} {PercentText}, {Detail}, {Note}";

    /// Null when the server reports neither a current nor a peak reading. <paramref name="warns"/>
    /// is whether a live session has crossed the compaction threshold.
    public static ContextGaugeReading? From(SessionStatsDto? stats, bool warns) {
        if (stats is null) return null;
        var peak = PeakPercent(stats);

        if (stats.AwaitingContextReading)
            return new(null, ToFraction(peak), SessionFactText.Unknown, CurrentHeading, "Compacted", "Waiting for the next reading", UsageTone.Unknown);

        if (SessionFactText.CurrentContextPercent(stats) is { } current) {
            var tokens = stats.CurrentContextTokens;
            var window = stats.CurrentContextWindow;
            var known = tokens is > 0 && window is > 0;
            var left = known ? $"{SessionFactText.Count(Math.Max(0, window!.Value - tokens!.Value))} left" : null;
            var peaked = peak is { } p && Math.Round(p) > Math.Round(current) ? $"peaked at {Percent(p)}" : null;
            var note = Join(warns ? "Nearly full" : null, left, peaked);
            return new(
                ToFraction(current),
                peaked is null ? null : ToFraction(peak),
                Percent(current),
                CurrentHeading,
                known ? Of(tokens!.Value, window!.Value) : $"{Percent(current)} used",
                note is null ? null : Capitalize(note),
                warns ? UsageTone.Warning : UsageTone.Neutral);
        }

        if (stats.CurrentContextTokens is > 0 and var unsized)
            return new(null, null, SessionFactText.Unknown, CurrentHeading, $"{SessionFactText.Count(unsized)} tokens", null, UsageTone.Unknown);

        if (peak is { } only) {
            var window = Window(stats);
            var detail = stats.PeakContextTokens > 0 && window is > 0 ? Of(stats.PeakContextTokens, window.Value) : $"{Percent(only)} used";
            return new(ToFraction(only), null, Percent(only), PeakHeading, detail, null, UsageTone.Neutral);
        }

        if (stats.PeakContextTokens > 0)
            return new(null, null, SessionFactText.Unknown, PeakHeading, $"{SessionFactText.Count(stats.PeakContextTokens)} tokens", null, UsageTone.Unknown);

        return null;
    }

    // An older server sends no resolved window; a zero in either field means none was reported.
    static long? Window(SessionStatsDto stats) =>
        stats.ContextWindow is > 0 ? stats.ContextWindow
        : stats.PeakContextWindow is > 0 ? stats.PeakContextWindow
        : null;

    static double? PeakPercent(SessionStatsDto stats) =>
        stats.ContextUsagePercent
        ?? (stats.PeakContextTokens > 0 && Window(stats) is > 0 and var window ? 100.0 * stats.PeakContextTokens / window : null);

    static double? ToFraction(double? percent) => percent is { } p ? Math.Clamp(p / 100.0, 0, 1) : null;

    static string Percent(double percent) => Math.Round(percent).ToString(CultureInfo.InvariantCulture) + "%";

    static string Of(long tokens, long window) => $"{SessionFactText.Count(tokens)} of {SessionFactText.Count(window)} tokens";

    static string? Join(params string?[] parts) {
        var present = parts.Where(p => p is not null).ToArray();
        return present.Length == 0 ? null : string.Join(" · ", present);
    }

    static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
