using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.Views.MarkdownViewHarness;

namespace Capacitor.App.Tests.Unit.Views;

/// Right-clicking text opens the Kcap panel, not Fluent's MenuFlyout, and its rows act on the
/// control that was clicked.
public class TextContextMenuTests {
    static Window ShowIn(Control content) {
        var window = new Window { Content = content, Width = 500, Height = 300 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return window;
    }

    static FlyoutPresenter RightClick(Window window, Control target, Control owner, Point? at = null) {
        var point = at is { } inOwner ? owner.TranslatePoint(inOwner, window)!.Value
            : target.TranslatePoint(new Point(4, target.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Right);
        window.MouseUp(point, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
        return owner.ContextFlyout is Flyout { IsOpen: true, Content: Control { Parent: FlyoutPresenter presenter } }
            ? presenter
            : throw new InvalidOperationException("no flyout opened");
    }

    static Button Row(FlyoutPresenter presenter, string label) =>
        presenter.GetVisualDescendants().OfType<Button>().Single(b => b.Content is string text && text == label);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Text_boxes_and_selectable_text_take_the_kcap_menu() {
        await RunOnUiAsync(async () => {
            var box = new TextBox { Text = "typed" };
            var block = new SelectableTextBlock { Text = "shown" };
            var window = ShowIn(new StackPanel { Children = { box, block } });
            try {
                await Assert.That(box.ContextFlyout).IsSameReferenceAs(TextContextMenu.ForTextBox);
                await Assert.That(block.ContextFlyout).IsSameReferenceAs(TextContextMenu.ForSelectableTextBlock);
            } finally { window.Close(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Right_clicking_chat_text_offers_copy_of_the_selection() {
        await RunOnUiAsync(async () => {
            var (window, view, _) = Show("Some chat text.");
            try {
                view.SelectAll();
                var presenter = RightClick(window, Paragraphs(view).Single(), view);
                await Assert.That(presenter.Classes).Contains("kcapPanel");
                var copy = Row(presenter, "Copy selection");
                await Assert.That(copy.IsEnabled).IsTrue();
                copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Assert.That(await TopLevel.GetTopLevel(view)!.Clipboard!.TryGetTextAsync()).IsEqualTo("Some chat text.");
            } finally { window.Close(); }
        });
    }

    /// Pins the right button to the menu: it never opens the link, and the menu offers to copy it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Right_clicking_a_link_offers_to_copy_it_without_opening_it() {
        await RunOnUiAsync(async () => {
            var (window, view, opened) = Show("See [docs](https://example.com/docs) now.");
            try {
                var paragraph = Paragraphs(view).Single();
                var glyph = paragraph.TextLayout.HitTestTextPosition("See ".Length);
                var link = paragraph.TranslatePoint(new Point(glyph.X + paragraph.Padding.Left + 2, glyph.Height / 2 + paragraph.Padding.Top), view)!.Value;
                var presenter = RightClick(window, paragraph, view, at: link);
                await Assert.That(opened).IsEmpty();

                var copy = Row(presenter, "Copy link");
                await Assert.That(copy.IsVisible).IsTrue();
                copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Assert.That(await TopLevel.GetTopLevel(view)!.Clipboard!.TryGetTextAsync()).IsEqualTo("https://example.com/docs");
            } finally { window.Close(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Right_clicking_a_link_chip_offers_to_copy_its_address_without_opening_it() {
        await RunOnUiAsync(async () => {
            var (window, view, opened) = Show("See https://github.com/kurrent-io/kcap/pull/2625 now.");
            try {
                var presenter = RightClick(window, All<GitHubLinkChip>(view).Single(), view);
                await Assert.That(opened).IsEmpty();

                Row(presenter, "Copy link").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Assert.That(await TopLevel.GetTopLevel(view)!.Clipboard!.TryGetTextAsync()).IsEqualTo("https://github.com/kurrent-io/kcap/pull/2625");
            } finally { window.Close(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Markdown_link_and_selection_copy_preserve_request_order() => RunOnUiAsync(async () => {
        var (window, view, _) = Show("See [docs](https://example.com/docs) now.");
        var unblock = new TaskCompletionSource();
        try {
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("before");
            var paragraph = Paragraphs(view).Single();
            var glyph = paragraph.TextLayout.HitTestTextPosition("See ".Length);
            var link = paragraph.TranslatePoint(new Point(glyph.X + paragraph.Padding.Left + 2, glyph.Height / 2 + paragraph.Padding.Top), view)!.Value;
            var presenter = RightClick(window, paragraph, view, at: link);
            await Assert.That(Row(presenter, "Copy link").IsVisible).IsTrue();

            var earlier = MarkdownClipboard.InOrder(async () => {
                await unblock.Task;
                await clipboard.SetTextAsync("earlier");
            });
            var linkCopy = view.CopyLinkAsync();
            string? afterLink = null;
            var readAfterLink = MarkdownClipboard.InOrder(async () => afterLink = await clipboard.TryGetTextAsync());
            view.SelectAll();
            var selectionCopy = view.CopySelectionAsync();
            view.ClearSelection();
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("before");
            unblock.SetResult();
            await Task.WhenAll(earlier, linkCopy, readAfterLink, selectionCopy);
            await Assert.That(afterLink).IsEqualTo("https://example.com/docs");
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("See docs now.");
        } finally {
            unblock.TrySetResult();
            window.Close();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Copy_link_is_left_out_off_a_link() {
        await RunOnUiAsync(async () => {
            var (window, view, _) = Show("Plain words before [docs](https://example.com/docs).");
            try {
                var presenter = RightClick(window, Paragraphs(view).Single(), view);
                await Assert.That(Row(presenter, "Copy link").IsVisible).IsFalse();
            } finally { window.Close(); }
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Copy_is_withdrawn_while_nothing_is_selected() {
        await RunOnUiAsync(async () => {
            var (window, view, _) = Show("Some chat text.");
            try {
                var presenter = RightClick(window, Paragraphs(view).Single(), view);
                await Assert.That(Row(presenter, "Copy selection").IsEnabled).IsFalse();
                await Assert.That(Row(presenter, "Select all").IsEnabled).IsTrue();
            } finally { window.Close(); }
        });
    }

    sealed class Asker(bool grouped) : IAskAboutThis {
        public readonly List<ChatItemViewModel> Asked = [];
        public bool CanAskAbout(ChatItemViewModel item) => grouped && item.Key is not null;
        public void AskAbout(ChatItemViewModel item) => Asked.Add(item);
    }

    /// "Ask about this" is offered on a message only where the chat it sits in can point an ask at it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_menu_offers_ask_about_this_only_in_a_group_chat(bool grouped) {
        await RunOnUiAsync(async () => {
            var asker = new Asker(grouped);
            var item = new AssistantTextItem("A reply.") { Key = new(7, 0) };
            var view = new MarkdownView { Text = "A reply.", Width = 400 };
            var window = ShowIn(new Panel { DataContext = asker, Children = { new ChatMessageRow { DataContext = item, Children = { view } } } });
            try {
                var presenter = RightClick(window, Paragraphs(view).Single(), view);
                var ask = Row(presenter, "Ask about this");
                await Assert.That(ask.IsVisible).IsEqualTo(grouped);
                if (!grouped) return;
                ask.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                await Assert.That(asker.Asked.Single()).IsSameReferenceAs(item);
            } finally { window.Close(); }
        });
    }
}
