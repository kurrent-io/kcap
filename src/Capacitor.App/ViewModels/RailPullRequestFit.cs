namespace Capacitor.App.ViewModels;

/// How many of a session's PRs a rail row has room for.
public static class RailPullRequestFit {
    /// The most of the leading <paramref name="chipWidths"/> that fit, at least one. Whatever is left
    /// of <paramref name="total"/> needs room for its count too.
    public static int Count(IReadOnlyList<double> chipWidths, double moreWidth, double spacing, double room, int total) {
        for (var count = chipWidths.Count; count > 1; count--) {
            var needed = chipWidths.Take(count).Sum() + spacing * (count - 1) + (total > count ? spacing + moreWidth : 0);
            if (needed <= room) return count;
        }

        return 1;
    }
}
