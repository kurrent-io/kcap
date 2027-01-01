using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.App.Tests.Unit.Views;

[NotInParallel("AvaloniaSession")]
public class RailRowSmokeTests {
    /// A style that names a missing brush paints nothing, and Avalonia hit-tests only what is painted.
    [Test]
    [Arguments(DesktopLookAndFeel.Classic)]
    [Arguments(DesktopLookAndFeel.Modern)]
    public Task A_row_opens_from_its_whitespace_and_shows_it_is_open(DesktopLookAndFeel look) => AvaloniaSession.RunOnUiAsync(async () => {
        using var appearance = new AppearanceScope();
        using var directory = new FakeAgentDirectory();
        directory.Rows.AddOrUpdate(AgentRow.FromLocal(
            new AgentStatusDto("a", "agent", "claude", "/src/alpha", "Running", null, null, null, DateTime.UtcNow, null, null) { Title = "First" },
            new RepoIdentity("repo:acme/alpha", "alpha")));
        using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System, rail: rail);
        var window = new MainWindow { DataContext = vm, Width = 1400, Height = 800 };
        try {
            window.Show();
            appearance.Apply(DesktopTheme.Dark, look);
            AppearanceScope.Pump(window);
            await Assert.That(window.Classes.Contains(DesktopModernChrome.GlassClass)).IsEqualTo(look == DesktopLookAndFeel.Modern);
            var row = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b is { DataContext: RailSessionViewModel, IsEffectivelyVisible: true } && b.Classes.Contains("railRow"));
            var whitespace = row.TranslatePoint(new Point(row.Bounds.Width - 60, 8), window)!.Value;

            var clicks = 0;
            row.Click += (_, _) => clicks++;

            await ClickAsync(1);
            rail.OpenSessionKey = "local:a";
            window.MouseMove(new Point(900, 500));
            AppearanceScope.Pump(window);
            await Assert.That(row.Classes.Contains("selected")).IsTrue();
            var fill = row.GetVisualDescendants().OfType<ContentPresenter>().First().Background as ISolidColorBrush;
            await Assert.That(fill?.Color.A ?? 0).IsGreaterThan((byte)0);
            await ClickAsync(2);

            async Task ClickAsync(int expected) {
                // The hover fill replaces the resting one, and the press is hit-tested against it.
                window.MouseMove(whitespace);
                AppearanceScope.Pump(window);
                window.MouseDown(whitespace, MouseButton.Left);
                window.MouseUp(whitespace, MouseButton.Left);
                AppearanceScope.Pump(window);
                await Assert.That(clicks).IsEqualTo(expected);
            }
        } finally { window.Close(); }
    });

    /// The mark is the row's only sign of where the session runs, so it names the machine to a pointer and a screen reader.
    [Test]
    public Task Only_a_row_on_another_machine_carries_the_machine_mark() => AvaloniaSession.RunOnUiAsync(async () => {
        using var directory = new FakeAgentDirectory();
        directory.Rows.AddOrUpdate([
            AgentRow.FromLocal(new AgentStatusDto("a", "agent", "claude", "/src/alpha", "Running", null, null, null, DateTime.UtcNow, null, null) { Title = "Here" },
                new RepoIdentity("repo:acme/alpha", "alpha")),
            AgentRow.FromRemote(new AgentInstanceDto {
                AgentId = "r", Status = "running", DaemonName = "studio", OwnerUserId = "u", Vendor = "claude", Title = "There", RepoOwner = "acme", RepoName = "alpha",
                SessionStartedAt = DateTimeOffset.UtcNow.AddHours(-3),
            }),
        ]);
        using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
        var vm = new MainWindowViewModel(new FakeDaemonClientService(), CancellationToken.None, TestActivity.New(), TimeProvider.System, rail: rail);
        var window = new MainWindow { DataContext = vm, Width = 1400, Height = 800 };
        try {
            window.Show();
            AppearanceScope.Pump(window);
            var mark = window.GetVisualDescendants().OfType<Border>().Where(border => border is { Name: "SessionMachineMark", IsEffectivelyVisible: true }).ToList();

            await Assert.That(mark.Select(border => ((RailSessionViewModel)border.DataContext!).Primary)).IsEquivalentTo(["There"]);
            await Assert.That(ToolTip.GetTip(mark[0]) as string).Contains("studio");
            await Assert.That(AutomationProperties.GetName(mark[0])).Contains("studio");
            window.MouseMove(mark[0].TranslatePoint(new Point(6, 6), window)!.Value);
            AppearanceScope.Pump(window);
            await Assert.That(mark[0].IsPointerOver).IsTrue().Because("the tip opens only for an element the pointer reaches");
        } finally { window.Close(); }
    });
}
