using System.Globalization;

namespace Capacitor.App.ViewModels;

/// When a chat message was recorded, in the viewer's time zone: the time alone for a message from the
/// day it is shown, with Yesterday or the weekday within the past week, the date before that, and the
/// full stamp as the tooltip.
public sealed record ChatTimestamp(string Label, string Tip) {
    readonly string? _clock;

    /// The day on its own (Today, Yesterday, a weekday or a date), for lists that name each day once.
    public string Day { get; init; } = "";

    /// The time of day on its own.
    public string Clock { get => _clock ?? Label; init => _clock = value; }

    public static ChatTimestamp? Of(DateTimeOffset? at, TimeProvider time) {
        if (at is not { } stamp) return null;
        var local = TimeZoneInfo.ConvertTime(stamp, time.LocalTimeZone);
        var today = TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).Date;
        var daysAgo = (today - local.Date).Days;
        var label = daysAgo switch {
            0 => local.ToString("HH:mm", CultureInfo.InvariantCulture),
            1 => local.ToString("'Yesterday' HH:mm", CultureInfo.InvariantCulture),
            > 1 and < 7 => local.ToString("dddd HH:mm", CultureInfo.InvariantCulture),
            _ when local.Year == today.Year => local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture),
            _ => local.ToString("MMM d yyyy, HH:mm", CultureInfo.InvariantCulture),
        };
        return new ChatTimestamp(
            label,
            local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)) {
            Day = daysAgo switch {
                0 => "Today",
                1 => "Yesterday",
                > 1 and < 7 => local.ToString("dddd", CultureInfo.InvariantCulture),
                _ when local.Year == today.Year => local.ToString("MMM d", CultureInfo.InvariantCulture),
                _ => local.ToString("MMM d yyyy", CultureInfo.InvariantCulture),
            },
            Clock = local.ToString("HH:mm", CultureInfo.InvariantCulture),
        };
    }
}
