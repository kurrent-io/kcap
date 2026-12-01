namespace Capacitor.App.ViewModels.GroupChats;

/// Offsets for a group's merged lines: milliseconds since the epoch × 1024, which sits above any
/// session event number, nudged so they keep rising in delivery order.
public static class GroupFeedOffsets {
    /// Strictly above <paramref name="previous"/>.
    public static long After(long previous, DateTimeOffset at) {
        var offset = Timed(at);
        return offset > previous ? offset : previous + 1;
    }

    /// For a line prepended by an older page: strictly below <paramref name="next"/>.
    public static long Before(long next, DateTimeOffset at) {
        var offset = Timed(at);
        return offset < next ? offset : next - 1;
    }

    static long Timed(DateTimeOffset at) => at.ToUnixTimeMilliseconds() * 1024;
}
