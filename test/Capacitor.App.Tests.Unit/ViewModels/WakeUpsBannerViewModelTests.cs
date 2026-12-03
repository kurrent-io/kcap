using System.Globalization;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// The strip above the composer: folded to a header that counts down, one row per pending wake-up when opened, and
/// ticking only while it has something to show. Its commands run through the UI thread, hence RunOnUiAsync.
public class WakeUpsBannerViewModelTests {
    static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    static FakeTimeProvider At(string utcNow) {
        var time = new FakeTimeProvider(Utc(utcNow));
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        return time;
    }

    static PendingWakeUp Due(DateTimeOffset fireAt, string prompt) => new(Guid.NewGuid(), fireAt, prompt, Claimed: false);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Show_lists_rows_soonest_first_and_folds() {
        await RunOnUiAsync(async () => {
            var time = At("2026-12-01T13:55:00Z");
            using var banner = new WakeUpsBannerViewModel(time);

            banner.Show(new([Due(Utc("2026-12-01T13:59:00Z"), "Read CI\nand reviews"), Due(Utc("2026-12-02T09:00:00Z"), "Merge")], time.GetUtcNow()));

            await Assert.That(banner.HasRows).IsTrue();
            await Assert.That(banner.Count).IsEqualTo(2);
            await Assert.That(banner.IsExpanded).IsFalse();
            await Assert.That(banner.Rows.Select(r => r.Summary)).IsEquivalentTo(new[] { "Read CI", "Merge" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(banner.Rows[0].Prompt).IsEqualTo("Read CI\nand reviews");
            await Assert.That(banner.Rows[0].TimeText).IsEqualTo("13:59");
            await Assert.That(banner.Rows[1].TimeText).IsEqualTo("Dec 2, 09:00");
            await Assert.That(banner.Rows[0].StateText).IsEqualTo("in 4:00");
            await Assert.That(banner.HeaderText).IsEqualTo("2 wake-ups · next in 4:00");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Tick_counts_down_and_switches_to_waking_up() {
        await RunOnUiAsync(async () => {
            var time = At("2026-12-01T13:55:00Z");
            using var banner = new WakeUpsBannerViewModel(time);
            banner.Show(new([Due(time.GetUtcNow() + TimeSpan.FromSeconds(2), "Read CI")], time.GetUtcNow()));
            var ticked = 0;
            banner.Ticked += () => ticked++;
            await Assert.That(banner.HeaderText).IsEqualTo("Wake-up in 0:02");

            time.Advance(TimeSpan.FromSeconds(2));
            banner.Tick();

            await Assert.That(banner.HeaderText).IsEqualTo("Waking up…");
            await Assert.That(banner.Rows.Single().StateText).IsEqualTo("Waking up…");
            await Assert.That(ticked).IsGreaterThanOrEqualTo(1);
        });
    }

    /// A re-read hands over a new listing; a row that stays keeps its object, so its container is not rebuilt.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_new_listing_keeps_the_rows_that_stay() {
        await RunOnUiAsync(async () => {
            var time = At("2026-12-01T13:55:00Z");
            using var banner = new WakeUpsBannerViewModel(time);
            var item = Due(Utc("2026-12-01T13:59:00Z"), "Read CI");
            banner.Show(new([item], time.GetUtcNow()));
            var row = banner.Rows.Single();

            banner.Show(new([item, Due(Utc("2026-12-01T15:00:00Z"), "Merge")], time.GetUtcNow() + TimeSpan.FromSeconds(5)));

            await Assert.That(banner.Rows[0]).IsSameReferenceAs(row);
            await Assert.That(banner.Count).IsEqualTo(2);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Show_null_hides_folds_and_stops_ticking() {
        await RunOnUiAsync(async () => {
            var time = At("2026-12-01T13:55:00Z");
            using var banner = new WakeUpsBannerViewModel(time);
            banner.Show(new([Due(Utc("2026-12-01T13:59:00Z"), "Read CI")], time.GetUtcNow()));
            await banner.ToggleCommand.Execute();
            await Assert.That(banner.IsExpanded).IsTrue();

            banner.Show(null);

            await Assert.That(banner.HasRows).IsFalse();
            await Assert.That(banner.Count).IsEqualTo(0);
            await Assert.That(banner.IsExpanded).IsFalse();
            await Assert.That(banner.IsTickingForTesting).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Ticking_runs_only_while_there_are_rows() {
        await RunOnUiAsync(async () => {
            var time = At("2026-12-01T13:55:00Z");
            using var banner = new WakeUpsBannerViewModel(time);
            await Assert.That(banner.IsTickingForTesting).IsFalse();

            banner.Show(new([Due(Utc("2026-12-01T13:59:00Z"), "Read CI")], time.GetUtcNow()));

            await Assert.That(banner.IsTickingForTesting).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_accessible_name_carries_count_time_and_fold() {
        await RunOnUiAsync(async () => {
            var time = At("2026-12-01T13:55:00Z");
            using var banner = new WakeUpsBannerViewModel(time);
            banner.Show(new([Due(Utc("2026-12-01T13:59:00Z"), "Read CI")], time.GetUtcNow()));
            await Assert.That(banner.AccessibleName).IsEqualTo("Wake-ups, 1 pending, next at 13:59, collapsed");

            await banner.ToggleCommand.Execute();

            await Assert.That(banner.AccessibleName).IsEqualTo("Wake-ups, 1 pending, next at 13:59, expanded");
        });
    }
}
