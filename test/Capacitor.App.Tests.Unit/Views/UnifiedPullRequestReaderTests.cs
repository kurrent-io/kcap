using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.PullRequests;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.Views;

[NotInParallel("AvaloniaSession")]
public class UnifiedPullRequestReaderTests {
    [Test]
    public Task In_Modern_glass_the_page_scrolls_under_the_session_header_and_jumps_land_below_it() => RunOnUiAsync(async () => {
        using var appearance = new AppearanceScope();
        appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Classic);
        Application.Current!.Resources[PullRequestReaderHost.UnifiedReaderResource] = true;
        try {
            PullRequestContextViewModel? model = null;
            await using var scene = await DocsShotScenes.MainWindowAsync(arrange: vm => {
                vm.OpenSessionPullRequest("a1", AgentOrigin.Local, PullRequestWire.Subject(NorthwindPullRequestSource.Link));
                model = ((WorkspaceViewModel)vm.CurrentWorkspace!).PullRequests!;
                return Task.CompletedTask;
            });
            var window = scene.Window;
            window.Height = 760;
            window.Show();
            UnifiedPullRequestReader? reader = null;
            await WorkspaceFixtures.WaitUntilAsync(() => {
                AppearanceScope.Pump(window);
                reader = window.GetVisualDescendants().OfType<UnifiedPullRequestReader>().FirstOrDefault();
                return model is { CanReveal: true, IsReading: false } && reader?.DataContext is UnifiedPullRequestPage { ShowContent: true };
            }, what: "the unified reader");
            var header = window.GetVisualDescendants().OfType<Border>().First(border => border.Name == "SessionHeader");
            var host = window.GetVisualDescendants().OfType<PullRequestReaderHost>().Single();
            var unified = reader!;
            var scroll = unified.FindControl<ScrollViewer>("PageScroll")!;
            double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
            double HeaderBottom() => header.TranslatePoint(new Point(0, header.Bounds.Height), window)!.Value.Y;

            // Classic keeps the page below the header.
            await Assert.That(Top(host)).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);

            appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Modern);
            AppearanceScope.Pump(window);
            AppearanceScope.Pump(window);
            await Assert.That(Top(host)).IsLessThanOrEqualTo(Top(header) + 0.5);
            await Assert.That(scroll.Offset.Y).IsEqualTo(0);
            var title = unified.FindControl<TextBlock>("OverviewHeading")!;
            await Assert.That(Top(title)).IsGreaterThanOrEqualTo(HeaderBottom());

            var page = (UnifiedPullRequestPage)unified.DataContext!;
            page.Jump("reviewers");
            await WorkspaceFixtures.WaitUntilAsync(() => {
                AppearanceScope.Pump(window);
                return scroll.Offset.Y > 0;
            }, what: "the jump to reviewers");
            var reviewers = unified.FindControl<UnifiedPullRequestGroupView>("Reviewers")!;
            await Assert.That(Top(reviewers)).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);
            await Assert.That(Top(reviewers)).IsLessThanOrEqualTo(HeaderBottom() + 2);

            appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Classic);
            AppearanceScope.Pump(window);
            await Assert.That(Top(host)).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);
        } finally {
            Application.Current.Resources.Remove(PullRequestReaderHost.UnifiedReaderResource);
        }
    });

    [Test]
    public Task Returning_focus_to_the_page_keeps_the_restored_reading_position() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        h.Window.Height = 520;
        h.Source.PageItems = (section, _, _) => section == "conversation"
            ? Enumerable.Range(1, 14).Select(object (index) => new PullRequestCommentDto {
                Id = $"comment-{index}", Body = $"General comment {index}", Availability = "available" }).ToArray()
            : null;
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var page = (UnifiedPullRequestPage)reader.DataContext!;
        var scroll = reader.FindControl<ScrollViewer>("PageScroll")!;
        page.Jump("conversation");
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        var comments = reader.FindControl<UnifiedPullRequestGroupView>("GeneralComments")!;
        // Read well past the section's heading, so focusing that heading would have to scroll back.
        scroll.Offset = new Vector(0, scroll.Offset.Y + 400);
        AppearanceScope.Pump(h.Window);
        AppearanceScope.Pump(h.Window);
        await Assert.That(page.Anchor.Section).IsEqualTo("conversation");
        await Assert.That(comments.Heading.TranslatePoint(default, scroll)!.Value.Y).IsLessThan(0);
        var offset = scroll.Offset.Y;
        // Focus elsewhere first, as when the reader is replaced, so restoring it is a new focus event.
        var refresh = reader.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Refresh"));
        await Assert.That(refresh.Focus(NavigationMethod.Tab)).IsTrue();
        AppearanceScope.Pump(h.Window);
        await Assert.That(scroll.Offset.Y).IsEqualTo(offset);

        reader.FocusReader();
        AppearanceScope.Pump(h.Window);

        await Assert.That(comments.Heading.IsFocused).IsTrue();
        await Assert.That(scroll.Offset.Y).IsEqualTo(offset);
    });

    [Test]
    public Task The_disclosure_toggle_tells_hover_press_and_on_apart() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var threads = reader.FindControl<UnifiedPullRequestGroupView>("FileThreads")!;
        ((UnifiedPullRequestPage)reader.DataContext!).Jump("threads");
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        var toggle = threads.GetVisualDescendants().OfType<ToggleButton>().Single(item => Equals(item.Content, "Show resolved"));
        await Assert.That(toggle.IsEnabled).IsTrue();
        var presenter = toggle.GetVisualDescendants().OfType<ContentPresenter>().First(item => item.Name == "PART_ContentPresenter");
        Color Fill() => ((ISolidColorBrush)presenter.Background!).Color;
        var centre = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), h.Window)!.Value;

        var rest = Fill();
        h.Window.MouseMove(centre);
        AppearanceScope.Pump(h.Window);
        var hover = Fill();
        h.Window.MouseDown(centre, MouseButton.Left);
        AppearanceScope.Pump(h.Window);
        var pressed = Fill();
        h.Window.MouseUp(centre, MouseButton.Left);
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        await Assert.That(toggle.IsChecked).IsTrue();
        // Still under the pointer: being on must read differently from merely hovering.
        var onUnderPointer = Fill();
        h.Window.MouseMove(new Point(1, 1));
        AppearanceScope.Pump(h.Window);
        var on = Fill();

        await Assert.That(hover).IsNotEqualTo(rest);
        await Assert.That(pressed).IsNotEqualTo(hover);
        await Assert.That(on).IsNotEqualTo(rest);
        await Assert.That(on).IsNotEqualTo(hover);
        await Assert.That(onUnderPointer).IsNotEqualTo(hover);
    });
}
