using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.Accounts;
using DynamicData;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

public partial class ChatTabViewSmokeTests {
    /// The bar names the session's account, and leaves when the session has no account to describe.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Limits_names_the_sessions_account_and_leaves_without_one() =>
        RunWithNativePopupRootsAsync(async () => {
            var host = new Host(limitsBar: true);
            var path = Tmp.CreateFile("account.jsonl", [UserLine]);
            try {
                var limits = LimitsBar(host);
                await Assert.That(limits.IsEffectivelyVisible).IsFalse();

                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path, AccountDirectory = "/home/me/.claude-work", AccountId = "acc1", AccountLabel = "work",
                });
                await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
                host.Settle();

                await Assert.That(limits.IsEffectivelyVisible).IsTrue();
                var account = LimitsButton(host);
                await Assert.That(AutomationProperties.GetName(account)).IsEqualTo("Account limits");
                Click(host, account);
                var detail = (ScrollViewer)((Flyout)account.Flyout!).Content!;
                var texts = VisibleTexts(detail);
                await Assert.That(texts).Contains("work");
                await Assert.That(texts).Contains("/home/me/.claude-work");
                host.Press(PhysicalKey.Escape);

                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path });
                host.Settle();
                await Assert.That(limits.IsEffectivelyVisible).IsFalse();
            } finally { await host.CloseAsync(); }
        });

    /// The account describes the next message, so the bar goes with the composer once nothing can be sent.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Limits_leaves_with_the_composer_once_nothing_can_be_sent() => RunOnUiAsync(async () => {
        var host = new Host(limitsBar: true);
        var path = Tmp.CreateFile("account-ended.jsonl", [UserLine]);
        await host.AttachAsync(path);
        var agent = Agent("a1", "claude", hasTerminal: true) with {
            TranscriptPath = path, Status = "Running", AccountDirectory = "/home/me/.claude-work", AccountId = "acc1", AccountLabel = "work",
        };
        try {
            var limits = LimitsBar(host);
            host.Daemon.Agents.AddOrUpdate(agent);
            await (host.Chat.PendingReadForTesting ?? Task.CompletedTask);
            host.Settle();
            await Assert.That(limits.IsEffectivelyVisible).IsTrue();

            host.Daemon.Agents.AddOrUpdate(agent with { Status = "Completed" });
            host.Settle();
            host.Daemon.Agents.AddOrUpdate(agent with { Status = "Interrupted" });
            host.Settle();

            await Assert.That(host.View.FindControl<Border>("EndedComposerCard")!.IsEffectivelyVisible).IsTrue();
            await Assert.That(limits.IsEffectivelyVisible).IsFalse();
        } finally { await host.CloseAsync(); }
    });

    /// A hit limit is announced on the bar itself; the panel opens from the keyboard and the
    /// pointer alike onto its scroll region, which pages, and Escape hands focus back to the bar.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Limits_open_by_keyboard_and_pointer_and_dismiss_to_the_button() =>
        RunWithNativePopupRootsAsync(async () => {
            using var readings = new BehaviorSubject<AccountsSnapshotDto?>(StripReadings.Snapshot(
                StripReadings.Account("acc1", StripReadings.Blocked(TimeSpan.FromMinutes(65),
                    StripReadings.Window(300, 100, TimeSpan.FromMinutes(65)),
                    StripReadings.Window(10080, 81, TimeSpan.FromDays(3)),
                    StripReadings.Window(1440, 45, TimeSpan.FromHours(12))))));
            var host = new Host(show: false, accountReadings: readings, limitsBar: true);
            try {
                host.Window.Width = 460;
                host.Window.Height = 390;
                host.Show();
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = Tmp.CreateFile("limits.jsonl", [UserLine]),
                    AccountDirectory = StripReadings.Directory, AccountId = "acc1", AccountLabel = "work",
                });
                await WaitUntilAsync(() => { host.Settle(); return host.Chat.ShowsAccountUsage; }, what: "account limits");

                var account = LimitsButton(host);
                await Assert.That(account.IsEffectivelyVisible).IsTrue();
                await Assert.That(AutomationProperties.GetHelpText(account)).IsEqualTo("work. 5h 100%, 1d 45%, Week 81%. Limit hit · resets in 1h 05m");
                var flyout = (Flyout)account.Flyout!;
                var detailScroll = (ScrollViewer)flyout.Content!;
                NavigationMethod? focusMethod = null;
                detailScroll.GotFocus += (_, e) => focusMethod = e.NavigationMethod;
                account.Focus(NavigationMethod.Tab);
                host.Press(PhysicalKey.Enter);
                await Assert.That(flyout.IsOpen).IsTrue();
                await Assert.That(TopLevel.GetTopLevel(detailScroll)).IsSameReferenceAs(host.Window);
                var texts = detailScroll.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                await Assert.That(texts).Contains("Limit hit · resets in 1h 05m");
                await Assert.That(texts).Contains("100%");
                await Assert.That(texts).Contains("81%");
                await Assert.That(texts).Contains("resets in 1h 05m");
                await Assert.That(detailScroll.IsFocused).IsTrue();
                await Assert.That(focusMethod).IsEqualTo(NavigationMethod.Tab);
                host.Press(PhysicalKey.PageDown);
                host.Settle();
                await Assert.That(detailScroll.Offset.Y).IsGreaterThan(0);
                host.Press(PhysicalKey.Escape);
                await Assert.That(flyout.IsOpen).IsFalse();
                await Assert.That(account.IsFocused).IsTrue();

                Click(host, account);
                await Assert.That(flyout.IsOpen).IsTrue();
                await Assert.That(detailScroll.IsFocused).IsTrue();
                await Assert.That(focusMethod).IsEqualTo(NavigationMethod.Pointer);
                host.Press(PhysicalKey.PageUp);
                host.Settle();
                await Assert.That(detailScroll.Offset.Y).IsEqualTo(0);
                host.Press(PhysicalKey.Escape);
                await Assert.That(flyout.IsOpen).IsFalse();
                await Assert.That(account.IsFocused).IsTrue();
            } finally { await host.CloseAsync(); }
        });

    /// The panel says why there are no bars — no reading at all, none yet, only per-model windows —
    /// and drops that once a bar arrives.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Limits_explain_missing_and_unknown_usage_until_bars_arrive() =>
        RunWithNativePopupRootsAsync(async () => {
            using var readings = new BehaviorSubject<AccountsSnapshotDto?>(StripReadings.Snapshot());
            var host = new Host(accountReadings: readings, limitsBar: true);
            try {
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = Tmp.CreateFile("limits-summary.jsonl", [UserLine]),
                    AccountDirectory = StripReadings.Directory, AccountId = "acc1", AccountLabel = "work",
                });
                var limits = LimitsBar(host);
                await WaitUntilAsync(() => { host.Settle(); return limits.IsEffectivelyVisible; }, what: "the bar");
                var account = LimitsButton(host);
                Click(host, account);
                var flyout = (Flyout)account.Flyout!;
                var detail = (ScrollViewer)flyout.Content!;
                await Assert.That(flyout.IsOpen).IsTrue();
                await Assert.That(VisibleTexts(detail)).Contains(ChatTabViewModel.NoUsageReading);

                readings.OnNext(StripReadings.Snapshot(StripReadings.Account("acc1", null)));
                host.Settle();
                await Assert.That(VisibleTexts(detail)).Contains(AccountUsage.NoReadingTitle);
                await Assert.That(VisibleTexts(detail)).Contains(AccountUsage.NoReadingDetail);
                await Assert.That(VisibleTexts(detail)).DoesNotContain(AccountUsage.NoReading);
                await Assert.That(VisibleTexts(detail)).DoesNotContain(ChatTabViewModel.NoUsageReading);

                var window = StripReadings.Window(300, 42, TimeSpan.FromHours(2));
                readings.OnNext(StripReadings.Snapshot(StripReadings.Account("acc1", StripReadings.Reading(window with { LimitId = "sonnet" }))));
                host.Settle();
                await Assert.That(VisibleTexts(detail)).Contains("usage unknown · +1 per model");
                await Assert.That(VisibleTexts(detail)).Contains("updated just now");

                readings.OnNext(StripReadings.Snapshot(StripReadings.Account("acc1", StripReadings.Reading(window))));
                host.Settle();
                var texts = VisibleTexts(detail);
                await Assert.That(texts).Contains("42%");
                await Assert.That(texts).DoesNotContain("usage unknown · +1 per model");
                await Assert.That(texts).DoesNotContain(ChatTabViewModel.NoUsageReading);
            } finally { await host.CloseAsync(); }
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Limits_show_an_exhausted_model_limit_beside_healthy_bars() =>
        RunWithNativePopupRootsAsync(async () => {
            var modelHit = new Cli.Core.Accounts.Readings.AccountReadingDto(1,
                [StripReadings.Window(300, 20, TimeSpan.FromHours(2)), new("claude_opus", 10080, 100, StripReadings.Now + TimeSpan.FromDays(2), StripReadings.Now)],
                null, null,
                new(StripReadings.Now.AddMinutes(-5), null, [new("claude_opus", 10080, StripReadings.Now + TimeSpan.FromDays(2), StripReadings.Now.AddMinutes(-5))]));
            using var readings = new BehaviorSubject<AccountsSnapshotDto?>(StripReadings.Snapshot(StripReadings.Account("acc1", modelHit)));
            var host = new Host(accountReadings: readings, limitsBar: true);
            try {
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = Tmp.CreateFile("model-hit.jsonl", [UserLine]),
                    AccountDirectory = StripReadings.Directory, AccountId = "acc1", AccountLabel = "work",
                });
                await WaitUntilAsync(() => { host.Settle(); return host.Chat.ShowsAccountUsage; }, what: "the bars");

                var account = LimitsButton(host);
                await Assert.That(AutomationProperties.GetHelpText(account)).IsEqualTo("work. 5h 20%. " + ChatTabViewModel.ModelLimitHit);
                await Assert.That(account.GetVisualDescendants().OfType<AppIcon>().Single(i => i.Name == "AccountLimitHitMark").IsEffectivelyVisible).IsTrue();
                Click(host, account);
                var texts = VisibleTexts((ScrollViewer)((Flyout)account.Flyout!).Content!);
                await Assert.That(texts).Contains("+1 per model · 1 hit");
                await Assert.That(texts).Contains("20%");
            } finally { await host.CloseAsync(); }
        });

    /// Narrowing the pane drops the reset, then shortens the account; the percentages never move out of view.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_narrow_limits_bar_keeps_its_percentages() => RunOnUiAsync(async () => {
        using var readings = new BehaviorSubject<AccountsSnapshotDto?>(StripReadings.Snapshot(
            StripReadings.Account("acc1", StripReadings.Reading(
                StripReadings.Window(300, 42, TimeSpan.FromHours(2)), StripReadings.Window(10080, 81, TimeSpan.FromDays(3))))
                with { Label = "someone.with.a.long.name@example.com" }));
        var host = new Host(accountReadings: readings, limitsBar: true);
        try {
            host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                TranscriptPath = Tmp.CreateFile("narrow.jsonl", [UserLine]), AccountDirectory = StripReadings.Directory, AccountId = "acc1",
            });
            await WaitUntilAsync(() => { host.Settle(); return host.Chat.ShowsAccountUsage; }, what: "the bars");
            var bar = LimitsBar(host);
            var account = Part("LimitsAccount");
            var usage = Part("LimitsUsage");
            var reset = Part("LimitsReset");
            var (accountWidth, usageWidth) = (account.Bounds.Width, usage.Bounds.Width);
            await Assert.That(VisibleTexts(usage)).Contains("42%");
            await Assert.That(VisibleTexts(usage)).Contains("81%");
            await Assert.That(reset.Bounds.Width).IsGreaterThan(0);

            Resize(accountWidth + usageWidth + 80);
            await Assert.That(reset.Bounds.Width).IsEqualTo(0);
            await Assert.That(account.Bounds.Width).IsEqualTo(accountWidth);

            Resize(usageWidth + 140);
            await Assert.That(account.Bounds.Width).IsLessThan(accountWidth);
            await Assert.That(account.Bounds.Width).IsGreaterThan(0);
            await Assert.That(usage.Bounds.Width).IsEqualTo(usageWidth);
            await Assert.That(usage.TranslatePoint(new Point(usageWidth, 0), bar)!.Value.X).IsLessThanOrEqualTo(bar.Bounds.Width);

            Control Part(string name) => bar.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);
            void Resize(double width) { host.Window.Width = width; host.Settle(); }
        } finally { await host.CloseAsync(); }
    });

    static SessionLimitsBar LimitsBar(Host host) => host.Window.GetVisualDescendants().OfType<SessionLimitsBar>().Single();

    /// The bar is its own control, so its button sits in a name scope of its own.
    static Button LimitsButton(Host host) =>
        LimitsBar(host).GetVisualDescendants().OfType<Button>().Single(x => x.Name == "AccountLimitsButton");
}
