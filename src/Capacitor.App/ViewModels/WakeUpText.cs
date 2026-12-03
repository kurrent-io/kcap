using System.Globalization;
using Capacitor.App.Services;

namespace Capacitor.App.ViewModels;

/// The words the composer strip, the rail and the status card share about a session's pending wake-ups.
public static class WakeUpText {
    public static string Countdown(TimeSpan remaining) {
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        return remaining.TotalHours < 1 ? Invariant($"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}")
            : remaining.TotalDays < 1 ? Invariant($"{(int)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}")
            : Invariant($"{(int)remaining.TotalDays}d {remaining.Hours}h");
    }

    public static string Relative(TimeSpan remaining) =>
        remaining.TotalMinutes < 1 ? "in under a minute"
        : remaining.TotalHours < 1 ? Invariant($"in {(int)remaining.TotalMinutes}m")
        : remaining.TotalDays < 1 ? Invariant($"in {(int)remaining.TotalHours}h {remaining.Minutes}m")
        : Invariant($"in {(int)remaining.TotalDays}d {remaining.Hours}h");

    /// The prompt is written by the agent for itself; its first line is what it will check.
    public static string Summary(string prompt) =>
        prompt.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";

    public static string Header(SessionWakeUps wakeUps, TimeProvider time) {
        var now = time.GetUtcNow();
        var next = wakeUps.Next;
        var many = wakeUps.Items.Count > 1;
        var phrase = wakeUps.PhaseOf(next, now) switch {
            WakeUpPhase.Upcoming => many ? $"next in {Countdown(next.FireAt - now)}" : $"Wake-up in {Countdown(next.FireAt - now)}",
            WakeUpPhase.WakingUp => many ? "waking up…" : "Waking up…",
            _                    => many ? $"overdue since {TimeOf(next, time)}" : $"Overdue since {TimeOf(next, time)}",
        };
        return many ? Invariant($"{wakeUps.Items.Count} wake-ups · {phrase}") : phrase;
    }

    /// The status line every session surface adds under its status word; null without a pending wake-up.
    public static string? Fact(SessionWakeUps? wakeUps, TimeProvider time) {
        if (wakeUps is null) return null;
        var now = time.GetUtcNow();
        var next = wakeUps.Next;
        var fact = wakeUps.PhaseOf(next, now) switch {
            WakeUpPhase.Upcoming => $"Wake-up at {TimeOf(next, time)} ({Relative(next.FireAt - now)})",
            WakeUpPhase.WakingUp => "Waking up",
            _                    => $"Wake-up overdue since {TimeOf(next, time)}",
        };
        return wakeUps.Items.Count > 1 ? Invariant($"{fact} · {wakeUps.Items.Count} pending") : fact;
    }

    public static string RowState(SessionWakeUps wakeUps, PendingWakeUp item, DateTimeOffset now) => wakeUps.PhaseOf(item, now) switch {
        WakeUpPhase.Upcoming => $"in {Countdown(item.FireAt - now)}",
        WakeUpPhase.WakingUp => "Waking up…",
        _                    => "Overdue",
    };

    public static string TimeOf(PendingWakeUp item, TimeProvider time) => ChatTimestamp.Of(item.FireAt, time)!.Label;

    static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
