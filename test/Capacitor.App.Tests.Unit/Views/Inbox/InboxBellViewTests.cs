using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services.Inbox;
using Capacitor.App.Tests.Unit.ViewModels.Inbox;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Inbox;
using Capacitor.App.Views;
using Capacitor.App.Views.Inbox;
using Capacitor.Remote.Models;
using RxUnit = System.Reactive.Unit;

namespace Capacitor.App.Tests.Unit.Views.Inbox;

/// The bell in a real main window: it sits beside Help once the server offers notifications, names its unread count,
/// and its panel acts on a card through the API.
[NotInParallel("AvaloniaSession")]
public class InboxBellViewTests {
    [Test]
    public Task The_bell_shows_its_count_and_its_panel_marks_a_card_read() => AvaloniaSession.RunWithNativePopupRootsAsync(async () => {
        var api = new FakeInboxApi {
            Count = new(InboxReadKind.Ready, new() { Count = 3 }),
            Page = new(InboxReadKind.Ready, new() {
                UnreadCount = 3,
                Items = [new() { LogicalId = "n1", Version = 2, IsUnread = true, Type = "pass_received", Title = "Pavel passed you work",
                    UpdatedAt = DateTimeOffset.UtcNow, LinkUrl = "/passes/p1", LinkLabel = "Open pass" }],
            }),
        };
        var status = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        var settingsOpened = 0;
        using var bell = new InboxBellViewModel(api, status, new Subject<RxUnit>(), _ => { }, () => settingsOpened++);
        var service = new FakeDaemonClientService();
        var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System) { Inbox = bell };
        var window = new MainWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var rail = window.FindDescendantOfType<SessionRailView>()!;
            var button = rail.FindControl<Button>("RailInboxButton")!;
            await Assert.That(button.IsEffectivelyVisible).IsTrue();
            await Assert.That(AutomationProperties.GetName(button)).IsEqualTo("Notifications, 3 unread");
            await Assert.That(rail.FindControl<Border>("RailInboxBadge")!.IsEffectivelyVisible).IsTrue();

            var flyout = (Flyout)button.Flyout!;
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(bell.IsOpen).IsTrue();
            var panel = (InboxPanelView)flyout.Content!;
            // The card's own binding is what is under test: a synthesized pointer click into the popup does not land
            // reliably on every headless platform.
            var markRead = panel.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Mark read");
            await Assert.That(markRead.IsEffectivelyVisible).IsTrue();
            markRead.Command!.Execute(markRead.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(api.Calls).Contains("read n1@2");

            // The header's own binding is what is under test here: the button runs the bell's command, and the bell
            // closes the panel before settings open.
            var settings = panel.FindControl<Button>("InboxSettingsButton")!;
            await Assert.That(settings.IsEffectivelyVisible).IsTrue();
            settings.Command!.Execute(settings.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(settingsOpened).IsEqualTo(1);
            await Assert.That(flyout.IsOpen).IsFalse();
        } finally {
            window.Close();
        }
    });

    /// A full page builds views only for the cards in sight: laying out every card each time the panel opens is too slow.
    [Test]
    public Task A_full_panel_lays_out_only_the_cards_in_view() => AvaloniaSession.RunWithNativePopupRootsAsync(async () => {
        var items = Enumerable.Range(0, InboxBellViewModel.PageSize).Select(i => new NotificationItemDto {
            LogicalId = $"n{i}", Version = 1, IsUnread = true, Type = "pass_received", Title = $"Pass {i}",
            UpdatedAt = DateTimeOffset.UtcNow, LinkUrl = $"/passes/p{i}", LinkLabel = "Open pass" }).ToList();
        var api = new FakeInboxApi {
            Count = new(InboxReadKind.Ready, new() { Count = items.Count }),
            Page = new(InboxReadKind.Ready, new() { UnreadCount = items.Count, Items = items }),
        };
        var status = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        using var bell = new InboxBellViewModel(api, status, new Subject<RxUnit>(), _ => { }, () => { });
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System) { Inbox = bell };
        var window = new MainWindow { DataContext = vm, Height = 800 };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var button = window.FindDescendantOfType<SessionRailView>()!.FindControl<Button>("RailInboxButton")!;
            var flyout = (Flyout)button.Flyout!;
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();

            var list = ((InboxPanelView)flyout.Content!).FindControl<ScrollViewer>("InboxList")!.FindDescendantOfType<ItemsControl>()!;
            await Assert.That(bell.Items.Count).IsEqualTo(items.Count);
            var realized = list.GetRealizedContainers().Count();
            await Assert.That(realized).IsGreaterThan(0).And.IsLessThan(items.Count);
        } finally {
            window.Close();
        }
    });

    [Test]
    public Task Without_notifications_the_footer_keeps_only_help() => AvaloniaSession.RunOnUiAsync(async () => {
        var api = new FakeInboxApi { Surfaces = new(InboxReadKind.Ready, new UserSurfacesResponseDto { Notifications = false }) };
        var status = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        using var bell = new InboxBellViewModel(api, status, new Subject<RxUnit>(), _ => { }, () => { });
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System) { Inbox = bell };
        var window = new MainWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var rail = window.FindDescendantOfType<SessionRailView>()!;
            await Assert.That(rail.FindControl<Button>("RailInboxButton")!.IsEffectivelyVisible).IsFalse();
            await Assert.That(rail.FindControl<Button>("RailHelpButton")!.IsEffectivelyVisible).IsTrue();
        } finally {
            window.Close();
        }
    });

    /// The open panel is at most 70% of the window and inside it, also after the window shrinks under it.
    [Test]
    [Arguments(1000, 1000)]
    [Arguments(1000, 560)]
    public Task The_panel_stays_inside_the_window_as_it_resizes(int openedAt, int resizedTo) => AvaloniaSession.RunWithNativePopupRootsAsync(async () => {
        var items = Enumerable.Range(0, 40).Select(i => new NotificationItemDto { LogicalId = $"n{i}", Version = 1, IsUnread = true,
            Type = "pass_received", Title = $"Pavel passed you work {i}", UpdatedAt = DateTimeOffset.UtcNow }).ToList();
        var api = new FakeInboxApi { Page = new(InboxReadKind.Ready, new() { UnreadCount = items.Count, Items = items }) };
        var status = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        using var bell = new InboxBellViewModel(api, status, new Subject<RxUnit>(), _ => { }, () => { });
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System) { Inbox = bell };
        var window = new MainWindow { DataContext = vm, Height = openedAt };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var button = window.FindDescendantOfType<SessionRailView>()!.FindControl<Button>("RailInboxButton")!;
            var flyout = (Flyout)button.Flyout!;
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            window.Height = resizedTo;
            Dispatcher.UIThread.RunJobs();

            var popup = TopLevel.GetTopLevel((InboxPanelView)flyout.Content!)!;
            var top = popup.PointToScreen(default).Y - window.PointToScreen(default).Y;
            // Forty cards overflow any window, so the panel sits at its cap.
            await Assert.That(window.Bounds.Height).IsEqualTo(resizedTo);
            await Assert.That(popup.Bounds.Height).IsLessThanOrEqualTo(window.Bounds.Height * 0.7 + 2);
            await Assert.That(popup.Bounds.Height).IsGreaterThan(window.Bounds.Height * 0.7 - 2);
            await Assert.That(top).IsGreaterThanOrEqualTo(0);
            await Assert.That(top + popup.Bounds.Height).IsLessThanOrEqualTo(window.Bounds.Height);
        } finally {
            window.Close();
        }
    });

    /// The bell sits at the rail's right end, on the window's left side: the panel opens rightward over the window's
    /// content, not leftward past the window's edge onto whatever is beside it.
    [Test]
    public Task The_panel_opens_into_the_window() => AvaloniaSession.RunWithNativePopupRootsAsync(async () => {
        var api = new FakeInboxApi { Page = new(InboxReadKind.Ready, new() { UnreadCount = 1, Items = [new() { LogicalId = "n1", Version = 1,
            IsUnread = true, Type = "pass_received", Title = "Pavel passed you work", UpdatedAt = DateTimeOffset.UtcNow }] }) };
        var status = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        using var bell = new InboxBellViewModel(api, status, new Subject<RxUnit>(), _ => { }, () => { });
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System) { Inbox = bell };
        // Room on the screen to the window's left, so nothing but the placement keeps the panel off it.
        var window = new MainWindow { DataContext = vm, Width = 1200, Height = 900, WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(700, 0) };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var button = window.FindDescendantOfType<SessionRailView>()!.FindControl<Button>("RailInboxButton")!;
            var flyout = (Flyout)button.Flyout!;
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();

            var popup = TopLevel.GetTopLevel((InboxPanelView)flyout.Content!)!;
            var left = popup.PointToScreen(default).X - window.PointToScreen(default).X;
            var bellLeft = button.PointToScreen(default).X - window.PointToScreen(default).X;
            await Assert.That(left).IsGreaterThanOrEqualTo(0);
            await Assert.That(left).IsGreaterThanOrEqualTo(bellLeft);
            await Assert.That(left + popup.Bounds.Width).IsLessThanOrEqualTo(window.Bounds.Width);
        } finally {
            window.Close();
        }
    });

    /// Card actions carry exclusive rank classes (primary does not stay masked by ghost) and share one height.
    [Test]
    public Task Card_action_buttons_keep_distinct_ranks_and_one_height() => AvaloniaSession.RunWithNativePopupRootsAsync(async () => {
        var api = new FakeInboxApi {
            Count = new(InboxReadKind.Ready, new() { Count = 1 }),
            Page = new(InboxReadKind.Ready, new() {
                UnreadCount = 1,
                Items = [new() {
                    LogicalId = "n1", Version = 1, IsUnread = true, Type = "approval", Title = "Approve deploy?",
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Buttons = [
                        new() { Answer = "approve", Label = "Approve", Style = "primary" },
                        new() { Answer = "later", Label = "Later", Style = "default" },
                        new() { Answer = "reject", Label = "Reject", Style = "danger" },
                    ],
                }],
            }),
        };
        var status = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        using var bell = new InboxBellViewModel(api, status, new Subject<RxUnit>(), _ => { }, () => { });
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System) { Inbox = bell };
        var window = new MainWindow { DataContext = vm };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var bellButton = window.FindDescendantOfType<SessionRailView>()!.FindControl<Button>("RailInboxButton")!;
            var flyout = (Flyout)bellButton.Flyout!;
            flyout.ShowAt(bellButton);
            Dispatcher.UIThread.RunJobs();

            var panel = (InboxPanelView)flyout.Content!;
            var buttons = panel.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Content is "Approve" or "Later" or "Reject")
                .ToDictionary(b => (string)b.Content!);
            var approve = buttons["Approve"];
            var later = buttons["Later"];
            var reject = buttons["Reject"];

            await Assert.That(approve.Classes.Contains("kcapPrimary")).IsTrue();
            await Assert.That(approve.Classes.Contains("kcapGhost")).IsFalse();
            await Assert.That(later.Classes.Contains("kcapGhost")).IsTrue();
            await Assert.That(reject.Classes.Contains("kcapDanger")).IsTrue();
            await Assert.That(reject.Classes.Contains("kcapGhost")).IsFalse();

            await Assert.That(later.Bounds.Height).IsEqualTo(approve.Bounds.Height);
            await Assert.That(reject.Bounds.Height).IsEqualTo(approve.Bounds.Height);
            await Assert.That(later.CornerRadius).IsEqualTo(approve.CornerRadius);
            await Assert.That(reject.CornerRadius).IsEqualTo(approve.CornerRadius);
        } finally {
            window.Close();
        }
    });
}
