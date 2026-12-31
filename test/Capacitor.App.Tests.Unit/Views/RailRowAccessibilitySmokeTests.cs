using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Remote.Models;
using static Capacitor.Tests.Helpers.FakeDaemonClientService;

namespace Capacitor.App.Tests.Unit.Views;

/// A screen reader hears that a row's server lane is down in the row's own name, not only in its hover tip.
[NotInParallel("AvaloniaSession")]
public class RailRowAccessibilitySmokeTests {
    [Test]
    public Task A_row_announces_a_down_lane_in_its_name() => AvaloniaSession.RunOnUiAsync(async () => {
        var service = new FakeDaemonClientService();
        service.SnapshotsSubject.OnNext(Snap(connection: "connected"));
        service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, null));
        using var directory = new FakeAgentDirectory();
        using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System);
        rail.State = RailState.All;
        var now = DateTimeOffset.UtcNow;
        directory.Rows.AddOrUpdate(AgentRow.FromServer(new RepoSessionDto {
            SessionId = "s1", Status = "active", Vendor = "claude", Title = "Quiet session",
            StartedAt = now.AddHours(-3), LastActivityAt = now.AddHours(-2),
            Repo = new() { Hash = "h", Owner = "acme", Name = "alpha" },
        }, hostedPresentation: false));
        var vm = new MainWindowViewModel(service, CancellationToken.None, TestActivity.New(), TimeProvider.System, rail: rail);
        var window = new MainWindow { DataContext = vm, Width = 1400, Height = 800 };
        try {
            window.Show();
            Pump(window);
            var row = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("railRow") && b.DataContext is RailSessionViewModel);
            var peer = ControlAutomationPeer.CreatePeerForElement(row);
            await Assert.That(peer.GetName()).IsEqualTo("Quiet session");

            directory.RemoteStale.OnNext(true);
            Pump(window);
            await Assert.That(peer.GetName())
                .IsEqualTo($"Quiet session, {RailSessionViewModel.LaneStaleNote}");
        } finally { window.Close(); }
    });

    static void Pump(Window window) {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.UpdateLayout();
    }
}
