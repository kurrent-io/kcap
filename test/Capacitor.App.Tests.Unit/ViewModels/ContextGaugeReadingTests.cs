using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.WorkItems;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class ContextGaugeReadingTests {
    [Test]
    public async Task No_reading_has_no_gauge() {
        await Assert.That(ContextGaugeReading.From(null, warns: false)).IsNull();
        await Assert.That(ContextGaugeReading.From(new SessionStatsDto(), warns: false)).IsNull();
    }

    [Test]
    public async Task A_current_reading_says_how_much_is_used_and_left() {
        var stats = new SessionStatsDto { CurrentContextTokens = 381_400, CurrentContextWindow = 475_000, PeakContextTokens = 381_400, ContextWindow = 475_000 };

        var gauge = ContextGaugeReading.From(stats, warns: false)!;

        await Assert.That(gauge.Fraction!.Value).IsEqualTo(0.803).Within(0.001);
        await Assert.That(gauge.PercentText).IsEqualTo("80%");
        await Assert.That(gauge.Heading).IsEqualTo("Context window");
        await Assert.That(gauge.Detail).IsEqualTo("381.4k of 475k tokens");
        await Assert.That(gauge.Note).IsEqualTo("93.6k left");
        await Assert.That(gauge.PeakFraction).IsNull();
        await Assert.That(gauge.Tone).IsEqualTo(UsageTone.Neutral);
    }

    [Test]
    public async Task A_warning_reading_leads_its_note_with_nearly_full() {
        var stats = new SessionStatsDto { CurrentContextTokens = 90_000, CurrentContextWindow = 100_000 };

        var gauge = ContextGaugeReading.From(stats, warns: true)!;

        await Assert.That(gauge.Note).IsEqualTo("Nearly full · 10k left");
        await Assert.That(gauge.Tone).IsEqualTo(UsageTone.Warning);
    }

    /// Only a compaction puts the peak above the reading, and the gauge marks where it was.
    [Test]
    public async Task A_peak_above_the_reading_is_marked_and_named() {
        var stats = new SessionStatsDto {
            CurrentContextTokens = 40_000, CurrentContextWindow = 200_000,
            PeakContextTokens = 184_000, ContextWindow = 200_000,
        };

        var gauge = ContextGaugeReading.From(stats, warns: false)!;

        await Assert.That(gauge.PeakFraction!.Value).IsEqualTo(0.92).Within(0.001);
        await Assert.That(gauge.Note).IsEqualTo("160k left · peaked at 92%");
    }

    [Test]
    public async Task A_compaction_awaiting_its_reading_is_unknown_not_empty() {
        var stats = new SessionStatsDto { AwaitingContextReading = true, PeakContextTokens = 150_000, ContextWindow = 200_000 };

        var gauge = ContextGaugeReading.From(stats, warns: true)!;

        await Assert.That(gauge.Fraction).IsNull();
        await Assert.That(gauge.PercentText).IsEqualTo(SessionFactText.Unknown);
        await Assert.That(gauge.Detail).IsEqualTo("Compacted");
        await Assert.That(gauge.Note).IsEqualTo("Waiting for the next reading");
        await Assert.That(gauge.Tone).IsEqualTo(UsageTone.Unknown);
    }

    [Test]
    public async Task A_percentage_alone_still_fills_the_gauge() {
        var gauge = ContextGaugeReading.From(new SessionStatsDto { CurrentContextPercent = 42.4 }, warns: false)!;

        await Assert.That(gauge.PercentText).IsEqualTo("42%");
        await Assert.That(gauge.Detail).IsEqualTo("42% used");
        await Assert.That(gauge.Note).IsNull();
    }

    [Test]
    public async Task A_current_count_without_a_window_is_shown_rather_than_the_peak() {
        var stats = new SessionStatsDto { CurrentContextTokens = 62_000, PeakContextTokens = 150_000, ContextWindow = 200_000 };

        var gauge = ContextGaugeReading.From(stats, warns: false)!;

        await Assert.That(gauge.Heading).IsEqualTo("Context window");
        await Assert.That(gauge.Detail).IsEqualTo("62k tokens");
        await Assert.That(gauge.Fraction).IsNull();
        await Assert.That(gauge.Tone).IsEqualTo(UsageTone.Unknown);
    }

    /// An older server sends only the peak, against a window it may report on the peak alone.
    [Test]
    public async Task Without_a_current_reading_the_gauge_shows_the_peak() {
        var stats = new SessionStatsDto { PeakContextTokens = 50_000, PeakContextWindow = 100_000 };

        var gauge = ContextGaugeReading.From(stats, warns: false)!;

        await Assert.That(gauge.Heading).IsEqualTo("Peak context");
        await Assert.That(gauge.Detail).IsEqualTo("50k of 100k tokens");
        await Assert.That(gauge.Fraction!.Value).IsEqualTo(0.5);
    }

    [Test]
    public async Task A_zero_resolved_window_falls_back_to_the_peak_window() {
        var stats = new SessionStatsDto { PeakContextTokens = 50_000, ContextWindow = 0, PeakContextWindow = 100_000 };

        var gauge = ContextGaugeReading.From(stats, warns: false)!;

        await Assert.That(gauge.PercentText).IsEqualTo("50%");
        await Assert.That(gauge.Detail).IsEqualTo("50k of 100k tokens");
    }

    [Test]
    public async Task A_reading_over_the_window_fills_the_gauge_and_no_more() {
        var gauge = ContextGaugeReading.From(new SessionStatsDto { CurrentContextTokens = 210_000, CurrentContextWindow = 200_000 }, warns: true)!;

        await Assert.That(gauge.Fraction).IsEqualTo(1.0);
        await Assert.That(gauge.Note).IsEqualTo("Nearly full · 0 left");
    }
}
