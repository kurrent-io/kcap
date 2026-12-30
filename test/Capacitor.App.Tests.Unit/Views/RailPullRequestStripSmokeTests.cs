using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.PullRequests;
using DynamicData;
using TUnit.Assertions.Enums;
using static Capacitor.Tests.Helpers.FakeDaemonClientService;

namespace Capacitor.App.Tests.Unit.Views;

/// A session's PRs on its rail row: as many as the row has room for, the rest behind a count.
[NotInParallel("AvaloniaSession")]
public class RailPullRequestStripSmokeTests {
    sealed class Rail(Window window, BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>> prs, List<int> openedPrs, List<string> openedSessions) {
        public Window Window => window;
        public List<int> OpenedPrs => openedPrs;
        public List<string> OpenedSessions => openedSessions;
        public Border Card => window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("railSession"));
        public Button Row => Card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("railRow"));
        public Button[] Chips => [.. Buttons.Where(b => b.Name != "SessionMorePullRequests")];
        public Button? More => Buttons.SingleOrDefault(b => b.Name == "SessionMorePullRequests");
        public Control? Focused => window.FocusManager.GetFocusedElement() as Control;
        IEnumerable<Button> Buttons => Card.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("railPr") && b.IsEffectivelyVisible);

        public string[] Labels => [.. Chips.Select(Label)];
        public int Hidden => More is { } more ? int.Parse(Label(more)[1..], System.Globalization.CultureInfo.InvariantCulture) : 0;

        static string Label(Button button) => button.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.IsEffectivelyVisible && t.Text is ['#' or '+', ..]).Text!;

        public void Show(params RailPullRequestMenuItem[] items) {
            prs.OnNext(items.Length == 0 ? [] : new Dictionary<string, RailPullRequestSummary> { ["s1"] = new(items) });
            Pump();
        }

        public void Resize(double width) {
            window.Width = width;
            Pump();
        }

        public void Click(Control target) {
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
        }

        public void Press(PhysicalKey key) {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Pump();
        }

        public void Pump() {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    static RailPullRequestMenuItem Item(int number, string lifecycle = "Merged") =>
        new(PullRequestWire.Subject(FakePullRequestSource.Link(number)), $"Change {number}", lifecycle);

    static RailPullRequestMenuItem[] Five => [Item(3601), Item(3602), Item(3603, "Open"), Item(3604), Item(3605)];

    static Task WithRailAsync(bool simplified, string status, Func<Rail, Task> body) => AvaloniaSession.RunOnUiAsync(async () => {
        var service = new FakeDaemonClientService();
        service.SnapshotsSubject.OnNext(Snap(connection: "connected"));
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
        using var directory = new FakeAgentDirectory();
        using var prs = new BehaviorSubject<IReadOnlyDictionary<string, RailPullRequestSummary>>(new Dictionary<string, RailPullRequestSummary>());
        var openedPrs = new List<int>();
        var openedSessions = new List<string>();
        using var rail = new SessionRailViewModel(directory, openedSessions.Add, _ => { }, TimeProvider.System, pullRequests: prs,
            openPullRequest: (_, _, subject) => openedPrs.Add(subject!.Number));
        rail.State = RailState.All;
        directory.Rows.AddOrUpdate(AgentRow.FromLocal(new AgentStatusDto("a1", "agent", "claude", "/src/alpha", status, null, null, null,
            DateTime.UtcNow, null, null) { Title = "Retry the upload", SessionId = "s1" }, new RepoIdentity("repo:acme/alpha", "alpha")));
        var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, rail: rail);
        var view = new SessionRailView { DataContext = vm };
        view.Classes.Set("simplified", simplified);
        var window = new Window { Content = view, Width = 420, Height = 600 };
        try {
            window.Show();
            var host = new Rail(window, prs, openedPrs, openedSessions);
            host.Pump();
            await body(host);
        } finally {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task Wide_and_narrow_rails_show_as_many_prs_as_fit(bool simplified) => WithRailAsync(simplified, "Running", async rail => {
        rail.Show(Five);
        await Assert.That(rail.Labels).IsEquivalentTo(new[] { "#3603", "#3605", "#3604" }, CollectionOrdering.Matching);
        await Assert.That(rail.Hidden).IsEqualTo(2);

        rail.Resize(250);
        await Assert.That(rail.Chips.Length).IsGreaterThanOrEqualTo(1).And.IsLessThan(3);
        await Assert.That(rail.Chips.Length + rail.Hidden).IsEqualTo(5);
        var status = rail.Card.GetVisualDescendants().OfType<AgentStatusMark>().Single(m => m.IsEffectivelyVisible);
        var statusRight = status.TranslatePoint(new Point(status.Bounds.Width, 0), rail.Card)!.Value.X;
        await Assert.That(rail.Chips[0].TranslatePoint(default, rail.Card)!.Value.X).IsGreaterThanOrEqualTo(statusRight);

        rail.Resize(420);
        await Assert.That(rail.Chips.Length).IsEqualTo(3);
        await Assert.That(rail.Hidden).IsEqualTo(2);

        rail.Show(Item(1), Item(2), Item(3));
        await Assert.That(rail.Labels).IsEquivalentTo(new[] { "#3", "#2", "#1" }, CollectionOrdering.Matching);
        await Assert.That(rail.More).IsNull();
    });

    [Test]
    public Task Showing_more_prs_does_not_make_the_row_taller() => WithRailAsync(simplified: true, "Running", async rail => {
        rail.Show(Item(1));
        var height = rail.Card.Bounds.Height;
        rail.Show(Five);
        await Assert.That(rail.Card.Bounds.Height).IsEqualTo(height);
    });

    [Test]
    public Task A_finished_simplified_row_shows_one_pr_and_the_rest_as_a_count() => WithRailAsync(simplified: true, "Completed", async rail => {
        rail.Show(Five);
        await Assert.That(rail.Labels).IsEquivalentTo(new[] { "#3603" });
        await Assert.That(rail.Hidden).IsEqualTo(4);
        var title = rail.Card.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SimplifiedRowTitle");
        var titleRight = title.TranslatePoint(new Point(title.Bounds.Width, 0), rail.Card)!.Value.X;
        await Assert.That(rail.Chips[0].TranslatePoint(default, rail.Card)!.Value.X).IsGreaterThanOrEqualTo(titleRight);
    });

    [Test]
    public Task A_chip_opens_its_own_pr_and_not_the_session() => WithRailAsync(simplified: true, "Running", async rail => {
        rail.Show(Five);
        rail.Click(rail.Chips[1]);
        await Assert.That(rail.OpenedPrs).IsEquivalentTo(new[] { 3605 });
        await Assert.That(rail.OpenedSessions).IsEmpty();
        await Assert.That(AutomationProperties.GetName(rail.Chips[1])).IsEqualTo("Open PR #3605, Merged: Change 3605, for Retry the upload");
    });

    [Test]
    public Task More_opens_every_pr_in_order() => WithRailAsync(simplified: true, "Running", async rail => {
        rail.Show(Five);
        var more = rail.More!;
        rail.Click(more);
        var flyout = (Flyout)FlyoutBase.GetAttachedFlyout(more)!;
        await Assert.That(flyout.IsOpen).IsTrue();
        var options = ((StackPanel)((ScrollViewer)flyout.Content!).Content!).Children.OfType<Button>().ToArray();
        await Assert.That(options.Select(o => ((RailPullRequestMenuItem)o.DataContext!).Subject.Number))
            .IsEquivalentTo(new[] { 3603, 3605, 3604, 3602, 3601 }, CollectionOrdering.Matching);
        options[4].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        rail.Pump();
        await Assert.That(rail.OpenedPrs).IsEquivalentTo(new[] { 3601 });
        await Assert.That(flyout.IsOpen).IsFalse();
    });

    [Test]
    public Task Arrow_keys_walk_the_row_its_prs_and_the_count() => WithRailAsync(simplified: true, "Running", async rail => {
        rail.Show(Five);
        rail.Row.Focus(NavigationMethod.Directional);
        Button[] stops = [rail.Row, .. rail.Chips, rail.More!];
        foreach (var stop in stops.Skip(1)) {
            rail.Press(PhysicalKey.ArrowRight);
            await Assert.That(ReferenceEquals(rail.Focused, stop)).IsTrue();
        }
        rail.Press(PhysicalKey.ArrowRight);
        await Assert.That(ReferenceEquals(rail.Focused, stops[^1])).IsTrue();
        foreach (var stop in stops.Reverse().Skip(1)) {
            rail.Press(PhysicalKey.ArrowLeft);
            await Assert.That(ReferenceEquals(rail.Focused, stop)).IsTrue();
        }

        rail.Press(PhysicalKey.ArrowRight);
        rail.Press(PhysicalKey.ArrowUp);
        await Assert.That(rail.Focused!.Classes.Contains("railRepoHeader")).IsTrue();
    });

    /// Focus belongs to the PR, not to the place its chip had: a state change can reorder the row.
    [Test]
    public Task A_summary_refresh_keeps_focus_on_the_pr_or_returns_it_to_the_row() => WithRailAsync(simplified: true, "Running", async rail => {
        rail.Show(Item(1, "Open"), Item(2, "Open"));
        rail.Chips[0].Focus(NavigationMethod.Directional);
        rail.Show(Item(1, "Open"), Item(2));
        await Assert.That(rail.Labels).IsEquivalentTo(new[] { "#1", "#2" }, CollectionOrdering.Matching);
        await Assert.That(ReferenceEquals(rail.Focused, rail.Chips[1])).IsTrue();

        rail.Show(Item(1, "Open"));
        await Assert.That(ReferenceEquals(rail.Focused, rail.Row)).IsTrue();

        rail.Chips[0].Focus(NavigationMethod.Directional);
        rail.Show();
        await Assert.That(ReferenceEquals(rail.Focused, rail.Row)).IsTrue();
    });
}
