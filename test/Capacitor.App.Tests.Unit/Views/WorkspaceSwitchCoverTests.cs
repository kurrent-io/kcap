using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

public class WorkspaceSwitchCoverTests {
    /// The cover reproduces the outgoing pane pixel for pixel at 2x after the original content is
    /// hidden, then lifts when the view model's clock reaches the hold limit.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_switch_cover_shows_the_outgoing_pane_unmagnified_at_2x() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var sampled = await AvaloniaSession.DispatchAsync(() => {
                var service = new FakeDaemonClientService();
                var actions = NewActions();
                var time = new FakeTimeProvider();
                var vm = new MainWindowViewModel(
                    service, CancellationToken.None, TestActivity.New(), time,
                    workspaceFactory: agentId => new WorkspaceViewModel(
                        agentId, service, actions, new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(),
                        new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
                        new ScriptedLocalControlOps(), new NoAttachmentUploader()));
                var window = new MainWindow { DataContext = vm };
                window.Show();
                window.SetRenderScaling(2);
                try {
                    // The rail splitter paints over the pane but sits outside the captured visual.
                    window.RailSplitter.IsVisible = false;
                    var pane = Named<Panel>(window, "ContentPane");
                    var cover = Named<Control>(window, "SwitchCover");
                    var outgoing = Quadrants();
                    pane.Children.Insert(pane.Children.IndexOf(cover), outgoing);
                    Dispatcher.UIThread.RunJobs();
                    var area = new Rect(pane.TranslatePoint(default, window)!.Value, pane.Bounds.Size);
                    var before = Pixels(window.CaptureRenderedFrame()!, area);

                    vm.OpenSession("0123456789abcdef0123456789abcdef");
                    outgoing.IsVisible = false;
                    Dispatcher.UIThread.RunJobs();
                    var during = Pixels(window.CaptureRenderedFrame()!, area);
                    var covered = cover.IsVisible;

                    time.Advance(TimeSpan.FromMilliseconds(400));
                    Dispatcher.UIThread.RunJobs();
                    return (before, during, covered, lifted: !cover.IsVisible);
                } finally {
                    vm.CloseWorkspace();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });

            await Assert.That(sampled.covered).IsTrue();
            await Assert.That(sampled.before.Distinct().Count()).IsGreaterThanOrEqualTo(4);
            await Assert.That(sampled.during.Where((pixel, i) => pixel != sampled.before[i]).Count()).IsEqualTo(0);
            await Assert.That(sampled.lifted).IsTrue();
        });
    }

    /// The cover only hides the swap, so a pane that cannot be drawn into a still opens the session uncovered.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_still_that_cannot_be_drawn_leaves_the_switch_uncovered() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var (opened, covered) = await AvaloniaSession.DispatchAsync(() => {
                var service = new FakeDaemonClientService();
                var actions = NewActions();
                var vm = new MainWindowViewModel(
                    service, CancellationToken.None, TestActivity.New(), new FakeTimeProvider(),
                    workspaceFactory: agentId => new WorkspaceViewModel(
                        agentId, service, actions, new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(),
                        new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
                        new ScriptedLocalControlOps(), new NoAttachmentUploader()));
                var window = new MainWindow { DataContext = vm };
                window.Show();
                try {
                    var broken = new Undrawable();
                    Named<Panel>(window, "ContentPane").Children.Insert(0, broken);
                    Dispatcher.UIThread.RunJobs();
                    using var _ = window.CaptureRenderedFrame();

                    broken.Fails = true;
                    vm.OpenSession("0123456789abcdef0123456789abcdef");
                    broken.Fails = false;
                    return (vm.CurrentWorkspace is not null, Named<Control>(window, "SwitchCover").IsVisible);
                } finally {
                    vm.CloseWorkspace();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });

            await Assert.That(opened).IsTrue();
            await Assert.That(covered).IsFalse();
        });
    }

    sealed class Undrawable : Control {
        public bool Fails;

        public override void Render(DrawingContext context) {
            if (Fails) throw new InvalidOperationException("no surface");
        }
    }

    /// Modern islands clip to a 15px corner radius and apply scroll-edge opacity masks — both allocate
    /// offscreen layers that Avalonia's ImmediateRenderer double-magnifies if captured above 96 DPI.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Modern_switch_cover_shows_rounded_island_and_edge_fade_unmagnified_at_2x() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            var sampled = await AvaloniaSession.DispatchAsync(() => {
                using var appearance = new AppearanceScope();
                appearance.Apply(DesktopTheme.Light, DesktopLookAndFeel.Modern, highContrast: false, reduceMotion: true);
                var service = new FakeDaemonClientService();
                var actions = NewActions();
                var time = new FakeTimeProvider();
                var vm = new MainWindowViewModel(
                    service, CancellationToken.None, TestActivity.New(), time,
                    workspaceFactory: agentId => new WorkspaceViewModel(
                        agentId, service, actions, new FakeTerminalAttachClientFactory().Factory, () => new FakeTerminalSurface(),
                        new FakeTimeProvider(), new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
                        new ScriptedLocalControlOps(), new NoAttachmentUploader()));
                var window = new MainWindow { DataContext = vm, Width = 1200, Height = 800 };
                window.Show();
                window.SetRenderScaling(2);
                try {
                    window.RailSplitter.IsVisible = false;
                    Named<Control>(window, "LauncherIslandShadow").IsVisible = false;
                    var pane = Named<Panel>(window, "ContentPane");
                    var cover = Named<Control>(window, "SwitchCover");
                    var scroller = new ScrollViewer {
                        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                        Content = new Border { Height = 1400, Child = Quadrants() },
                    };
                    ScrollEdgeFade.SetFadeLength(scroller, 22);
                    var outgoing = new Border {
                        Classes = { "workspaceIslandShadow" },
                        Child = new Border {
                            Classes = { "workspaceIsland" },
                            Child = scroller,
                        },
                    };
                    pane.Children.Insert(pane.Children.IndexOf(cover), outgoing);
                    Dispatcher.UIThread.RunJobs();
                    scroller.Offset = new Vector(0, 300);
                    Dispatcher.UIThread.RunJobs();

                    var area = new Rect(outgoing.TranslatePoint(default, window)!.Value, outgoing.Bounds.Size).Deflate(20);
                    var before = Pixels(window.CaptureRenderedFrame()!, area);

                    vm.OpenSession("0123456789abcdef0123456789abcdef");
                    outgoing.IsVisible = false;
                    Dispatcher.UIThread.RunJobs();
                    var during = Pixels(window.CaptureRenderedFrame()!, area);

                    return (distinct: before.Distinct().Count(), shifted: ShiftedPixels(before, during, tolerance: 2), covered: cover.IsVisible);
                } finally {
                    vm.CloseWorkspace();
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });

            await Assert.That(sampled.covered).IsTrue();
            await Assert.That(sampled.distinct).IsGreaterThanOrEqualTo(4);
            await Assert.That(sampled.shifted).IsEqualTo(0);
        });
    }

    static int ShiftedPixels(int[] before, int[] during, int tolerance) {
        var count = 0;
        for (var i = 0; i < before.Length; i++) {
            var a = before[i];
            var b = during[i];
            if (a == b) continue;
            if (Math.Abs(((a >> 16) & 0xFF) - ((b >> 16) & 0xFF)) > tolerance
                || Math.Abs(((a >> 8) & 0xFF) - ((b >> 8) & 0xFF)) > tolerance
                || Math.Abs((a & 0xFF) - (b & 0xFF)) > tolerance)
                count++;
        }
        return count;
    }

    static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    static Grid Quadrants() {
        var grid = new Grid { RowDefinitions = new("*,*"), ColumnDefinitions = new("*,*") };
        IBrush[] fills = [Brushes.Red, Brushes.Lime, Brushes.Blue, Brushes.Yellow];
        for (var i = 0; i < fills.Length; i++) {
            var cell = new Border { Background = fills[i] };
            Grid.SetRow(cell, i / 2);
            Grid.SetColumn(cell, i % 2);
            grid.Children.Add(cell);
        }
        return grid;
    }

    static int[] Pixels(WriteableBitmap frame, Rect area) {
        var rect = PixelRect.FromRect(area, frame.Dpi.X / 96).Intersect(new PixelRect(frame.PixelSize));
        using var buffer = frame.Lock();
        var pixels = new int[rect.Width * rect.Height];
        for (var row = 0; row < rect.Height; row++)
            Marshal.Copy(buffer.Address + (rect.Y + row) * buffer.RowBytes + rect.X * 4, pixels, row * rect.Width, rect.Width);
        return pixels;
    }
}
