using System.Globalization;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// The words every wake-up surface shares: the strip's countdown and header, the rail's relative time and fact.
public class WakeUpTextTests {
    static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    static FakeTimeProvider At(string utcNow) {
        var time = new FakeTimeProvider(Utc(utcNow));
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        return time;
    }

    static PendingWakeUp Due(string fireAt, string prompt = "Read CI") => new(Guid.NewGuid(), Utc(fireAt), prompt, Claimed: false);

    [Test]
    [Arguments(272, "4:32")]
    [Arguments(5, "0:05")]
    [Arguments(3_900, "1:05:00")]
    [Arguments(97_200, "1d 3h")]
    public async Task Countdown_formats_by_magnitude(int seconds, string expected) =>
        await Assert.That(WakeUpText.Countdown(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);

    [Test]
    public async Task Countdown_clamps_below_zero() =>
        await Assert.That(WakeUpText.Countdown(TimeSpan.FromSeconds(-3))).IsEqualTo("0:00");

    [Test]
    [Arguments(30, "in under a minute")]
    [Arguments(240, "in 4m")]
    [Arguments(7_500, "in 2h 5m")]
    [Arguments(273_600, "in 3d 4h")]
    public async Task Relative_formats_by_magnitude(int seconds, string expected) =>
        await Assert.That(WakeUpText.Relative(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);

    [Test]
    public async Task Summary_is_the_first_non_blank_line() =>
        await Assert.That(WakeUpText.Summary("\n \n  Check CI \nthen reviews")).IsEqualTo("Check CI");

    [Test]
    public async Task Header_and_fact_follow_the_soonest_phase() {
        var upcoming = new SessionWakeUps([Due("2026-12-01T13:59:32Z")], Utc("2026-12-01T13:50:00Z"));
        var upcomingTwo = upcoming with { Items = [Due("2026-12-01T13:59:32Z"), Due("2026-12-01T15:00:00Z")] };
        var early = At("2026-12-01T13:55:00Z");
        await Assert.That(WakeUpText.Header(upcoming, early)).IsEqualTo("Wake-up in 4:32");
        await Assert.That(WakeUpText.Header(upcomingTwo, early)).IsEqualTo("2 wake-ups · next in 4:32");
        await Assert.That(WakeUpText.Fact(upcoming, early)).IsEqualTo("Wake-up at 13:59 (in 4m)");
        await Assert.That(WakeUpText.Fact(upcomingTwo, early)).IsEqualTo("Wake-up at 13:59 (in 4m) · 2 pending");

        var waking = new SessionWakeUps([Due("2026-12-01T13:59:00Z")], Utc("2026-12-01T13:55:00Z"));
        var wakingTwo = waking with { Items = [Due("2026-12-01T13:59:00Z"), Due("2026-12-01T15:00:00Z")] };
        var firing = At("2026-12-01T14:00:00Z");
        await Assert.That(WakeUpText.Header(waking, firing)).IsEqualTo("Waking up…");
        await Assert.That(WakeUpText.Header(wakingTwo, firing)).IsEqualTo("2 wake-ups · waking up…");
        await Assert.That(WakeUpText.Fact(waking, firing)).IsEqualTo("Waking up");

        var overdue = new SessionWakeUps([Due("2026-12-01T13:59:00Z")], Utc("2026-12-01T14:00:00Z"));
        var overdueTwo = overdue with { Items = [Due("2026-12-01T13:59:00Z"), Due("2026-12-01T15:00:00Z")] };
        var late = At("2026-12-01T14:01:00Z");
        await Assert.That(WakeUpText.Header(overdue, late)).IsEqualTo("Overdue since 13:59");
        await Assert.That(WakeUpText.Header(overdueTwo, late)).IsEqualTo("2 wake-ups · overdue since 13:59");
        await Assert.That(WakeUpText.Fact(overdue, late)).IsEqualTo("Wake-up overdue since 13:59");

        await Assert.That(WakeUpText.Fact(null, late)).IsNull();
    }
}
