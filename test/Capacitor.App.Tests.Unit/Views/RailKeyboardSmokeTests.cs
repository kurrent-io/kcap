using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using static Capacitor.Tests.Helpers.FakeDaemonClientService;

namespace Capacitor.App.Tests.Unit.Views;

/// The rail list is one Tab stop; arrow keys move through its headers and rows and fold groups.
[NotInParallel("AvaloniaSession")]
public class RailKeyboardSmokeTests {
    static void Pump(Window window) {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.UpdateLayout();
    }

    static Control? Focused(Window window) => window.FocusManager.GetFocusedElement() as Control;

    static string? Describe(Control? control) => control?.DataContext switch {
        RailGroupViewModel group => $"header:{group.Label}",
        RailSessionViewModel row => $"row:{row.Primary}",
        _ => control?.Name,
    };

    static async Task WithRailAsync(Func<Window, ItemsControl, Task> body, bool includeInbox = false) {
        var service = new FakeDaemonClientService();
        service.SnapshotsSubject.OnNext(Snap(connection: "connected"));
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
        using var directory = new FakeAgentDirectory();
        using var prs = new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(
            new Dictionary<string, RailPullRequestSummary> {
                ["s-done"] = new([new(PullRequestWire.Subject(FakePullRequestSource.Link(2958)), "Toast theme", "Merged")]),
            });
        using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, pullRequests: prs);
        rail.State = RailState.All;
        var now = DateTime.UtcNow;
        AgentRow Row(string id, string title, string repo, int minutesAgo) => AgentRow.FromLocal(
            new AgentStatusDto(id, "agent", "claude", $"/src/{repo}", "Running", null, null, null, now.AddMinutes(-minutesAgo), null, null) { Title = title },
            new RepoIdentity($"repo:acme/{repo}", repo));
        var doneWithPr = AgentRow.FromLocal(
            new AgentStatusDto("d", "agent", "claude", "/src/alpha", "Completed", null, null, null, now.AddHours(-2), null, null) {
                Title = "Toast notification banners theme with a very long session title",
                SessionId = "s-done",
            },
            new RepoIdentity("repo:acme/alpha", "alpha"));
        directory.Rows.AddOrUpdate([Row("a", "First", "alpha", 1), Row("b", "Second", "alpha", 2), doneWithPr, Row("c", "Third", "beta", 30)]);
        using var inboxStatus = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected));
        using var inboxRefresh = new Subject<System.Reactive.Unit>();
        using var bell = includeInbox
            ? new Capacitor.App.ViewModels.Inbox.InboxBellViewModel(
                new ViewModels.Inbox.FakeInboxApi { Count = new(Capacitor.App.Services.Inbox.InboxReadKind.Ready, new() { Count = 3 }) },
                inboxStatus, inboxRefresh, _ => { }, () => { })
            : null;
        var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, rail: rail) { Inbox = bell };
        var window = new MainWindow { DataContext = vm, Width = 1400, Height = 800 };
        try {
            window.Show();
            Pump(window);
            var list = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "RailGroups");
            await body(window, list);
        } finally { window.Close(); }
    }

    static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None) {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Pump(window);
    }

    [Test]
    public Task Arrow_keys_step_through_headers_and_rows() => AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, list) => {
        var first = list.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("railRepoHeader"));
        first.Focus(NavigationMethod.Tab);
        Pump(window);
        var seen = new List<string?> { Describe(Focused(window)) };
        for (var i = 0; i < 5; i++) {
            Press(window, PhysicalKey.ArrowDown);
            seen.Add(Describe(Focused(window)));
        }
        await Assert.That(string.Join(" > ", seen))
            .IsEqualTo("header:alpha > row:First > row:Second > row:Toast notification banners theme with a very long session title > header:beta > row:Third");

        Press(window, PhysicalKey.ArrowUp);
        await Assert.That(Describe(Focused(window))).IsEqualTo("header:beta");
        Press(window, PhysicalKey.Home);
        await Assert.That(Describe(Focused(window))).IsEqualTo("header:alpha");
        Press(window, PhysicalKey.End);
        await Assert.That(Describe(Focused(window))).IsEqualTo("row:Third");
    }));

    [Test]
    public Task Left_folds_a_group_and_right_unfolds_it() => AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, list) => {
        var row = list.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("railRow"));
        row.Focus(NavigationMethod.Tab);
        Pump(window);
        Press(window, PhysicalKey.ArrowLeft);
        await Assert.That(Describe(Focused(window))).IsEqualTo("header:alpha");
        var group = (RailGroupViewModel)Focused(window)!.DataContext!;

        Press(window, PhysicalKey.ArrowLeft);
        await Assert.That(group.IsExpanded).IsFalse();
        await Assert.That(Describe(Focused(window))).IsEqualTo("header:alpha");
        Press(window, PhysicalKey.ArrowDown);
        await Assert.That(Describe(Focused(window))).IsEqualTo("header:beta").Because("a folded group's rows are skipped");

        Press(window, PhysicalKey.ArrowUp);
        Press(window, PhysicalKey.ArrowRight);
        await Assert.That(group.IsExpanded).IsTrue();
    }));

    [Test]
    public Task Tab_leaves_the_list_from_any_row() => AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, list) => {
        var rows = list.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("railRow")).ToList();
        rows[0].Focus(NavigationMethod.Tab);
        Pump(window);
        Press(window, PhysicalKey.Tab);
        var after = Focused(window);
        await Assert.That(after).IsNotNull();
        await Assert.That(after!.GetVisualAncestors().Contains(list)).IsFalse();
    }));

    [Test]
    public Task Simplified_rail_flag_switches_chrome_live_and_preserves_keyboard_and_filter_pills() =>
        AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, list) => {
            static async Task AssertFooterIconCentredInButtonAsync(Window win, string buttonName, Size expectedButtonSize) {
                var btn = win.GetVisualDescendants().OfType<Button>().Single(b => b.Name == buttonName);
                var presenter = btn.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>()
                    .Single(p => p.Name == "PART_ContentPresenter");
                var icon = btn.GetVisualDescendants().OfType<AppIcon>().Single();
                await Assert.That(presenter.Bounds.Size).IsEqualTo(expectedButtonSize);
                var presenterCenter = presenter.TranslatePoint(new Point(presenter.Bounds.Width / 2, presenter.Bounds.Height / 2), win)!.Value;
                var iconCenter = icon.TranslatePoint(new Point(icon.Bounds.Width / 2, icon.Bounds.Height / 2), win)!.Value;
                await Assert.That(Math.Abs(presenterCenter.X - iconCenter.X)).IsLessThanOrEqualTo(0.5)
                    .Because($"{buttonName} icon center {iconCenter} must align with hover presenter center {presenterCenter}");
                await Assert.That(Math.Abs(presenterCenter.Y - iconCenter.Y)).IsLessThanOrEqualTo(0.5)
                    .Because($"{buttonName} icon center {iconCenter} must align with hover presenter center {presenterCenter}");
            }

            var vm = (MainWindowViewModel)window.DataContext!;
            var legacyHeader = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "LegacyRailHeader");
            var simplifiedHeader = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SimplifiedRailHeader");
            var activeFilters = window.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Name == "SimplifiedActiveFilters");

            await Assert.That(legacyHeader.IsEffectivelyVisible).IsTrue();
            await Assert.That(simplifiedHeader.IsEffectivelyVisible).IsFalse();
            await AssertFooterIconCentredInButtonAsync(window, "RailInboxButton", new Size(24, 24));
            await AssertFooterIconCentredInButtonAsync(window, "RailHelpButton", new Size(24, 24));

            vm.SimplifiedRail = true;
            Pump(window);

            await Assert.That(legacyHeader.IsEffectivelyVisible).IsFalse();
            await Assert.That(simplifiedHeader.IsEffectivelyVisible).IsTrue();
            await Assert.That(activeFilters.IsEffectivelyVisible).IsFalse();
            await AssertFooterIconCentredInButtonAsync(window, "RailInboxButton", new Size(28, 28));
            await AssertFooterIconCentredInButtonAsync(window, "RailHelpButton", new Size(28, 28));

            // Narrowing state shows a dismissible active-filter pill; resetting returns to 0px.
            vm.Rail!.State = RailState.Live;
            Pump(window);
            await Assert.That(activeFilters.IsEffectivelyVisible).IsTrue();

            vm.Rail.ResetFiltersCommand.Execute().Subscribe();
            Pump(window);
            await Assert.That(activeFilters.IsEffectivelyVisible).IsFalse();

            // Arrow navigation across headers and rows remains identical under the simplified rail.
            var first = list.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("railRepoHeader"));
            first.Focus(NavigationMethod.Tab);
            Pump(window);
            Press(window, PhysicalKey.ArrowDown);
            await Assert.That(Describe(Focused(window))).IsEqualTo("row:First");

            // Completed 1-line row with a PR keeps Title -> inline #PR -> rightmost Age strictly ordered and vertically centred in window coordinates.
            var prSession = list.GetVisualDescendants().OfType<Border>()
                .First(b => b.Classes.Contains("railSession") && b.DataContext is RailSessionViewModel { Id: "d" });
            var titleBlock = prSession.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SimplifiedRowTitle");
            var prLink = prSession.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SessionPullRequestLink");
            var ageBlock = prSession.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SimplifiedRowAge");
            var rowOrigin = prSession.TranslatePoint(default, window)!.Value;
            var titleRight = titleBlock.TranslatePoint(new Point(titleBlock.Bounds.Width, 0), window)!.Value.X;
            var prLeft = prLink.TranslatePoint(default, window)!.Value.X;
            var prRight = prLink.TranslatePoint(new Point(prLink.Bounds.Width, 0), window)!.Value.X;
            var prMidY = prLink.TranslatePoint(new Point(0, prLink.Bounds.Height / 2), window)!.Value.Y;
            var rowMidY = rowOrigin.Y + prSession.Bounds.Height / 2;
            var ageLeft = ageBlock.TranslatePoint(default, window)!.Value.X;
            await Assert.That(prLeft).IsGreaterThanOrEqualTo(titleRight - 1);
            await Assert.That(ageLeft).IsGreaterThanOrEqualTo(prRight - 1);
            await Assert.That(Math.Abs(prMidY - rowMidY)).IsLessThanOrEqualTo(2);

            // Opening the flyout exposes RadioButton selection state and closes cleanly on live flag flip.
            var filterBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SimplifiedFilterButton");
            var flyout = (Flyout)filterBtn.Flyout!;
            flyout.ShowAt(filterBtn);
            Pump(window);
            await Assert.That(flyout.IsOpen).IsTrue();
            var choices = ((Control)flyout.Content!).GetVisualDescendants().OfType<RadioButton>().ToList();
            await Assert.That(choices.Any(r => r.Content as string == "Repository" && r.IsChecked == true)).IsTrue();
            await Assert.That(choices.Any(r => r.Content as string == "Last updated" && r.IsChecked == true)).IsTrue();

            vm.SimplifiedRail = false;
            Pump(window);
            await Assert.That(flyout.IsOpen).IsFalse();

            vm.SimplifiedRail = true;
            window.Classes.Add("modern");
            Pump(window);
            await AssertFooterIconCentredInButtonAsync(window, "RailInboxButton", new Size(28, 28));
            await AssertFooterIconCentredInButtonAsync(window, "RailHelpButton", new Size(28, 28));
            var newBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SimplifiedNewSessionButton");
            var searchBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SimplifiedSearchButton");
            var composeIcon = newBtn.GetVisualDescendants().OfType<AppIcon>().Single(i => i.Classes.Contains("newSessionCompose"));
            await Assert.That(composeIcon.IsEffectivelyVisible).IsTrue();
            await Assert.That(newBtn.Bounds.Right).IsLessThanOrEqualTo(searchBtn.Bounds.Left);
        }, includeInbox: true));

    /// A screen reader selects a choice through its automation peer, which checks the radio without clicking it.
    [Test]
    public Task Selecting_a_view_choice_through_automation_applies_it() =>
        AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, _) => {
            var vm = (MainWindowViewModel)window.DataContext!;
            vm.SimplifiedRail = true;
            Pump(window);
            var filterBtn = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SimplifiedFilterButton");
            var flyout = (Flyout)filterBtn.Flyout!;
            flyout.ShowAt(filterBtn);
            Pump(window);
            var choices = ((Control)flyout.Content!).GetVisualDescendants().OfType<RadioButton>().ToList();

            Select(choices.Single(r => r.Content as string == "Date"));
            Select(choices.Single(r => r.Content as string == "Title"));
            Pump(window);

            await Assert.That(vm.Rail!.Grouping).IsEqualTo(RailGrouping.Date);
            await Assert.That(vm.Rail.Sort).IsEqualTo(RailSort.Title);

            static void Select(RadioButton choice) =>
                ((Avalonia.Automation.Provider.ISelectionItemProvider)Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(choice)).Select();
        }));

    /// The view and filters pane opens beside the rail, so the sessions it filters stay in view, and its
    /// magnified height stays within the window, at any text size and after a resize.
    [Test]
    [Arguments(1.0)]
    [Arguments(1.5)]
    public Task The_view_and_filters_pane_opens_beside_the_rail_without_covering_it(double textSize) =>
        AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, _) => {
            using var tmp = new TempDir();
            var setting = await UiScaleSetting.LoadAsync(new AppStateStore(tmp.PathTo("app-state.json")));
            await setting.SetAsync(textSize);
            ((MainWindow)window).ContentScale = setting;
            var vm = (MainWindowViewModel)window.DataContext!;
            vm.SimplifiedRail = true;
            Pump(window);
            var railView = window.GetVisualDescendants().OfType<SessionRailView>().Single();
            var filterBtn = railView.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SimplifiedFilterButton");
            var flyout = (Flyout)filterBtn.Flyout!;
            flyout.ShowAt(filterBtn);
            Pump(window);
            await Assert.That(flyout.IsOpen).IsTrue();

            var content = (Control)flyout.Content!;
            var railRight = railView.PointToScreen(new Point(railView.Bounds.Width, 0)).X;
            var paneLeft = content.PointToScreen(new Point(0, 0)).X;
            var buttonTop = filterBtn.PointToScreen(new Point(0, 0)).Y;
            var paneTop = content.PointToScreen(new Point(0, 0)).Y;
            await Assert.That(paneLeft).IsGreaterThanOrEqualTo(railRight + 8);
            await Assert.That(paneTop).IsLessThanOrEqualTo(buttonTop + (int)(20 * textSize));
            await Assert.That(content.MaxHeight * textSize).IsLessThanOrEqualTo(window.Bounds.Height);

            window.Height = 640;
            Pump(window);
            await Assert.That(content.MaxHeight * textSize).IsLessThanOrEqualTo(window.Bounds.Height);
        }));

    /// The density setting reaches the simplified rows, and a compact row keeps a 24-DIP target.
    [Test]
    public Task Compact_density_tightens_the_simplified_rows() => AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, list) => {
        ((MainWindowViewModel)window.DataContext!).SimplifiedRail = true;
        Pump(window);
        var row = list.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("railRow"));
        var comfortable = row.Bounds.Height;
        var reading = new DesktopReadingResources(Application.Current!);
        try {
            reading.Apply(new DesktopAppearancePreferences { Density = DesktopDensity.Compact });
            Pump(window);
            await Assert.That(row.Bounds.Height).IsLessThan(comfortable);
            await Assert.That(row.Bounds.Height).IsGreaterThanOrEqualTo(24);
        } finally {
            reading.Apply(new DesktopAppearancePreferences());
        }
    }));

    /// Focus inside a header menu lives in the menu's popup, not under the header, and must still land on the
    /// other header's matching button when the setting flips with the menu open.
    [Test]
    [Arguments(true, "SimplifiedFilterButton", "RailFilterButton")]
    [Arguments(false, "RailGroupButton", "SimplifiedFilterButton")]
    public Task Flipping_the_rail_with_a_header_menu_focused_moves_focus_to_the_other_header(bool fromSimplified, string menuButton, string expected) =>
        AvaloniaSession.RunOnUiAsync(() => WithRailAsync(async (window, _) => {
            var vm = (MainWindowViewModel)window.DataContext!;
            vm.SimplifiedRail = fromSimplified;
            Pump(window);
            var anchor = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == menuButton);
            var flyout = (Flyout)anchor.Flyout!;
            flyout.ShowAt(anchor);
            Pump(window);
            var choice = ((Control)flyout.Content!).GetVisualDescendants().OfType<Control>()
                .First(c => c is Button or RadioButton && c is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true });
            choice.Focus(NavigationMethod.Tab);
            Pump(window);
            await Assert.That(choice.IsFocused).IsTrue();

            vm.SimplifiedRail = !fromSimplified;
            Pump(window);

            await Assert.That(flyout.IsOpen).IsFalse();
            await Assert.That(Focused(window)?.Name).IsEqualTo(expected);
        }));
}
