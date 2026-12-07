using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

public partial class ChatTabViewSmokeTests {
    const string SelectionFirst = """{"type":"assistant","message":{"content":[{"type":"text","text":"Alpha **café**."}]}}""";
    const string SelectionSecond = """{"type":"user","message":{"role":"user","content":"You 👩🏽‍💻 reviewed."}}""";

    static Point TranscriptTextPosition(Host host, ChatItemViewModel item, int offset) {
        var block = host.View.GetVisualDescendants().OfType<MarkdownView>()
            .Single(c => c.IsEffectivelyVisible && ReferenceEquals(c.DataContext, item)).SelectionBlocks().First().Block;
        PresentAndLocate(host, block);
        var rect = block.TextLayout.HitTestTextPosition(offset);
        return block.TranslatePoint(new Point(rect.X + block.Padding.Left + 0.1, rect.Center.Y + block.Padding.Top), host.Window)!.Value;
    }

    static void CopyShortcut(Window window) {
        var hotkey = Application.Current!.PlatformSettings!.HotkeyConfiguration.Copy[0];
        window.KeyPressQwerty(PhysicalKey.C, (RawInputModifiers)hotkey.KeyModifiers);
        Dispatcher.UIThread.RunJobs();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Transcript_drag_copies_both_directions_and_survives_recycling() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        // Without marks, a prompt's only action is Copy, so Space on the latest action copies.
        var host = new Host(show: false, marks: false);
        try {
            reading.Apply(new());
            var live = new TextBlock { IsHitTestVisible = false, Opacity = 0 };
            AutomationProperties.SetLiveSetting(live, AutomationLiveSetting.Polite);
            var names = new NameScope();
            names.Register(LiveAnnouncer.PoliteName, live);
            NameScope.SetNameScope(host.Window, names);
            host.Window.Content = null;
            host.Window.Content = new Panel { Children = { host.View, live } };
            host.Show();
            var path = Tmp.CreateFile("selection.jsonl", Enumerable.Repeat(UserLine, 180).Concat([
                SelectionFirst, CallLine(1), ResultLine(1), CallLine(2), ResultLine(2), SelectionSecond,
            ]).ToArray());
            await host.LoadAsync(path);
            var first = host.Chat.Items.OfType<AssistantTextItem>().Single();
            var last = host.Chat.Items.OfType<UserTurnItem>().Last();
            var summary = OnlyGroup(host).Summary;
            var jump = host.View.FindControl<Button>("JumpToLatest")!;
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var clipboard = host.Window.Clipboard!;
            var expected = $"Alpha café.\n{summary}\nYou 👩🏽‍💻";
            foreach (var forward in new[] { true, false }) {
                var firstText = TranscriptTextPosition(host, first, 0);
                var lastText = TranscriptTextPosition(host, last, "You 👩🏽‍💻".Length);
                var (start, end) = forward ? (firstText, lastText) : (lastText, firstText);
                var viewportHeight = host.Scroll.Viewport.Height;
                await clipboard.SetTextAsync("before drag");
                host.Window.MouseMove(start);
                host.Window.MouseDown(start, MouseButton.Left);
                host.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                if (forward) {
                    var during = host.Scroll.Offset.Y;
                    await host.AppendLinesAndTickAsync(path, UserLine, UserLine);
                    await Assert.That(host.Scroll.Offset.Y).IsEqualTo(during);
                    await Assert.That(host.Scroll.Viewport.Height).IsEqualTo(viewportHeight);
                    await Assert.That(jump.IsVisible).IsFalse();
                } else {
                    await Assert.That(jump.Focus()).IsTrue();
                }
                await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo(expected);
                host.Window.MouseUp(end, MouseButton.Left);
                host.Settle();
                await Assert.That(jump.IsVisible).IsTrue();
                await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo(expected);
                await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsSameReferenceAs(items);
                CopyShortcut(host.Window);
                await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo(expected);
                await Assert.That(live.Text).IsEqualTo("Copied");
                if (forward) {
                    host.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
                    CopyShortcut(host.Window);
                    await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo(expected[..^"👩🏽‍💻".Length]);
                    host.Scroll.Offset += new Vector(0, viewportHeight - host.Scroll.Viewport.Height);
                    host.Settle();
                }
            }

            var offset = host.Scroll.Offset.Y;
            await host.AppendLinesAndTickAsync(path, UserLine, UserLine, UserLine, UserLine);
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(offset);
            await Assert.That(jump.IsVisible).IsTrue();
            WheelUp(host);
            host.Settle();
            await Assert.That(items.GetRealizedContainers().Any(c => ReferenceEquals(c.DataContext, first))).IsFalse();
            await clipboard.SetTextAsync("recycled sentinel");
            CopyShortcut(host.Window);
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo(expected);

            Click(host, jump);
            await Assert.That(host.AtBottom()).IsTrue();
            await Assert.That(jump.IsVisible).IsFalse();
            var latestAction = (Control)host.Window.FocusManager.GetFocusedElement()!;
            await Assert.That(latestAction.GetSelfAndVisualAncestors().OfType<Control>()
                .Any(c => items.IndexFromContainer(c) == items.ItemCount - 1)).IsTrue();
            await Assert.That(items.Focus()).IsFalse();
            await clipboard.SetTextAsync("latest action sentinel");
            host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            host.Settle();
            await Assert.That(await clipboard.TryGetTextAsync()).IsNotEqualTo("latest action sentinel");
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Transcript_shift_arrows_extend_over_rows_and_escape_clears_the_range() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            await host.LoadAsync(Tmp.CreateFile("keyboard-selection.jsonl", [SelectionFirst, SelectionSecond]));
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var jump = host.View.FindControl<Button>("JumpToLatest")!;
            var clipboard = host.Window.Clipboard!;

            void FocusFirst() {
                host.Composer.Focus();
                host.Window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift);
                host.Settle();
            }

            PaneCycle.Attach(host.Window);
            reading.Apply(new(DesktopDensity.Compact));
            host.Settle();
            FocusFirst();
            host.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
            await Assert.That(jump.Focus()).IsTrue();
            host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
            await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo("Alpha café.\nY");
            await Assert.That(list.IsFocused).IsTrue();
            await Assert.That(jump.Focus()).IsTrue();
            CopyShortcut(host.Window);
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("Alpha café.\nY");

            host.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Assert.That(host.View.HasTranscriptSelection).IsFalse();
            await Assert.That(list.Focus()).IsFalse();
            host.Window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            host.Settle();
            await Assert.That(host.View.HasTranscriptSelection).IsFalse();
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsTypeOf<Button>();
            host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            host.Settle();
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("You 👩🏽‍💻 reviewed.");
            host.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            host.Settle();
            var firstAction = (Control)host.Window.FocusManager.GetFocusedElement()!;
            await Assert.That(firstAction.GetSelfAndVisualAncestors().OfType<Control>()
                .Any(c => list.IndexFromContainer(c) == 0)).IsTrue();
            host.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
            await Assert.That(host.View.HasTranscriptSelection).IsTrue();

            host.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            host.Settle();
            await Assert.That(host.View.HasTranscriptSelection).IsFalse();
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsSameReferenceAs(firstAction);
            host.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
            await Assert.That(host.View.HasTranscriptSelection).IsTrue();

            // The range follows message keys, so a density change that reflows every row keeps it.
            AppearanceScope.ResetReading(reading);
            host.Settle();
            await Assert.That(host.View.HasTranscriptSelection).IsTrue();
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Select_all_from_plain_transcript_text_replaces_the_cross_row_range() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host();
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("selection-menu.jsonl", [
                SelectionFirst,
                """{"type":"user","message":{"content":"<bash-input>printf shown</bash-input>"}}""",
                SelectionSecond,
            ]));
            var first = host.Chat.Items.OfType<AssistantTextItem>().Single();
            var last = host.Chat.Items.OfType<UserTurnItem>().Single();
            host.Chat.Selection.Set(ChatSelection.Point.At(first, "Alpha café.", 0),
                ChatSelection.Point.At(last, last.Text, last.Text.Length));
            var plain = host.View.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(block => block.IsEffectivelyVisible && block.Text == "! printf shown");
            var flyout = (Flyout)plain.ContextFlyout!;
            void InvokeMenu(string label) {
                flyout.ShowAt(plain);
                host.Settle();
                var button = ((StackPanel)flyout.Content!).Children.OfType<Button>().Single(b => Equals(b.Content, label));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                host.Settle();
            }
            await Assert.That(host.View.HasTranscriptSelection).IsTrue();
            InvokeMenu("Select all");
            await Assert.That(host.View.HasTranscriptSelection).IsFalse();
            var clipboard = host.Window.Clipboard!;
            async Task VerifyCopyOrder(Action copy) {
                await clipboard.SetTextAsync("before");
                var release = new TaskCompletionSource();
                var earlier = MarkdownClipboard.InOrder(async () => {
                    await release.Task;
                    await clipboard.SetTextAsync("earlier");
                });
                try {
                    copy();
                    await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("before");
                } finally {
                    release.TrySetResult();
                    await earlier;
                    await MarkdownClipboard.InOrder(() => Task.CompletedTask);
                }
                await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("! printf shown");
            }
            await VerifyCopyOrder(() => InvokeMenu("Copy"));
            await Assert.That(plain.Focus()).IsTrue();
            await VerifyCopyOrder(() => CopyShortcut(host.Window));
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Dragging_onto_a_trailing_attachment_selects_through_the_last_visible_text() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("attachment-selection.jsonl", [SelectionFirst, SelectionSecond]));
            var first = host.Chat.Items.OfType<AssistantTextItem>().Single();
            var last = host.Chat.Items.OfType<UserTurnItem>().Single();
            var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
            rows.Insert(1, new UserTurnItem("", [new UserAttachment("middle.png", null)]) {
                Key = new(first.Key!.Value.Line, first.Key.Value.Index + 1),
            });
            rows.Add(new UserTurnItem("", [new UserAttachment("trailing.png", null)]) {
                Key = new(last.Key!.Value.Line, last.Key.Value.Index + 1),
            });
            host.Settle();
            var from = TranscriptTextPosition(host, first, 0);
            var to = PresentAndLocate(host, host.View.GetVisualDescendants().OfType<TextBlock>()
                .Single(block => block.Text == "trailing.png"));
            var clipboard = host.Window.Clipboard!;
            await clipboard.SetTextAsync("before drag");

            host.Window.MouseMove(from);
            host.Window.MouseDown(from, MouseButton.Left);
            host.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            host.Window.MouseUp(to, MouseButton.Left);
            CopyShortcut(host.Window);
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo($"Alpha café.\n{last.Text}");
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Folding_a_thinking_endpoint_clears_the_range_before_copy() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("fold-selection.jsonl", [ThinkingLine, SelectionSecond]));
            var first = host.Chat.Items.OfType<AssistantThinkingItem>().Single();
            var last = host.Chat.Items.OfType<UserTurnItem>().Single();
            var summary = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("thinkingSummary"));
            var from = TranscriptTextPosition(host, first, 0);
            var to = TranscriptTextPosition(host, last, 3);
            host.Window.MouseMove(from);
            host.Window.MouseDown(from, MouseButton.Left);
            host.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            host.Window.MouseUp(to, MouseButton.Left);
            host.Settle();
            await Assert.That(host.View.HasTranscriptSelection).IsTrue();

            await Assert.That(summary.Focus(NavigationMethod.Tab)).IsTrue();
            host.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            host.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            host.Settle();
            using var after = host.Window.CaptureRenderedFrame();

            await Assert.That(after).IsNotNull();
            await Assert.That(first.IsExpanded).IsFalse();
            await Assert.That(host.View.HasTranscriptSelection).IsFalse();
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Jump_to_latest_in_an_ended_session_focuses_the_latest_reply_action() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            var path = Tmp.CreateFile("ended-selection.jsonl", [SelectionFirst]);
            await host.LoadAsync(path);
            host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with { TranscriptPath = path, Status = "Completed" });
            var first = host.Chat.Items.OfType<AssistantTextItem>().Single();
            var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)host.Chat.Items;
            rows.AddRange(Enumerable.Range(0, 45).Select(_ => new SystemNoteItem("", "Session note")));
            host.Settle();
            host.Scroll.ScrollToEnd();
            host.Settle();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var jump = host.View.FindControl<Button>("JumpToLatest")!;
            var text = host.Chat.Selection.Read(first);
            host.Chat.Selection.Set(ChatSelection.Point.At(first, text, 0), ChatSelection.Point.At(first, text, text.Length));
            host.Settle();
            await Assert.That(host.Composer.IsEffectivelyVisible).IsFalse();
            await Assert.That(list.ContainerFromIndex(0)).IsNull();
            await Assert.That(jump.Focus()).IsTrue();

            host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            host.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            host.Settle();

            await Assert.That(jump.IsVisible).IsFalse();
            await Assert.That(host.View.HasTranscriptSelection).IsFalse();
            // The reply's footer, after its last note, holds the latest action.
            var focused = (Control)host.Window.FocusManager.GetFocusedElement()!;
            await Assert.That(focused.GetSelfAndVisualAncestors().OfType<Control>()
                .Any(c => list.IndexFromContainer(c) == list.ItemCount - 1)).IsTrue();
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Transcript_copy_rechecks_remote_access_when_a_clipboard_write_is_waiting() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var events = new FakeSessionEvents([
            RemoteFixtures.Event(0, CanonicalEventTypes.AssistantTextGenerated, """{"content":"First"}"""),
            RemoteFixtures.Event(1, CanonicalEventTypes.UserMessageReceived, """{"content":"Second"}"""),
        ]);
        var chat = new ChatTabViewModel("a1", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(),
            key => new RemoteTranscriptFeed(key, "gemini", access, events.Reader, lane, time, _ => { }, prefetch: 0),
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var reading = new DesktopReadingResources(Application.Current!);
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        var unblock = new TaskCompletionSource();
        try {
            reading.Apply(new());
            window.Show();
            await WaitUntilAsync(() => chat.Items.Count == 2, what: "the remote transcript");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var first = chat.Items.OfType<AssistantTextItem>().Single();
            var last = chat.Items.OfType<UserTurnItem>().Single();
            chat.Selection.Set(ChatSelection.Point.At(first, "First", 0), ChatSelection.Point.At(last, "Second", 6));
            await view.TranscriptSelectionCopy()!;
            var clipboard = window.Clipboard!;
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("First\nSecond");

            // A copy waiting its turn writes what was selected when it was asked for.
            await clipboard.SetTextAsync("before the copy");
            var waiting = new TaskCompletionSource();
            _ = MarkdownClipboard.InOrder(() => waiting.Task);
            var asked = view.TranscriptSelectionCopy()!;
            chat.Selection.Set(ChatSelection.Point.At(first, "First", 0), ChatSelection.Point.At(first, "First", 2));
            waiting.SetResult();
            await asked;
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("First\nSecond");

            await clipboard.SetTextAsync("sentinel");
            _ = MarkdownClipboard.InOrder(() => unblock.Task);
            var pending = view.TranscriptSelectionCopy()!;
            access.OnNext(SessionAccessState.Denied);
            unblock.SetResult();
            await pending;
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("sentinel");
            await Assert.That(chat.Selection.CopyText()).IsNull();
        } finally {
            unblock.TrySetResult();
            try {
                window.Close();
                await chat.TeardownAsync();
            } finally {
                AppearanceScope.ResetReading(reading);
            }
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_message_copy_waiting_for_the_clipboard_is_dropped_when_remote_access_is_refused() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var events = new FakeSessionEvents([
            RemoteFixtures.Event(0, CanonicalEventTypes.AssistantTextGenerated, """{"content":"Before\n\n```\nsecret code\n```"}"""),
        ]);
        var chat = new ChatTabViewModel("a1", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(),
            key => new RemoteTranscriptFeed(key, "gemini", access, events.Reader, lane, time, _ => { }, prefetch: 0),
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        var unblock = new TaskCompletionSource();
        try {
            window.Show();
            await WaitUntilAsync(() => chat.Items.OfType<AssistantTextItem>().Any(), what: "the remote transcript");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var message = view.GetVisualDescendants().OfType<MarkdownView>().First(m => m.DataContext is AssistantTextItem);
            var codeCopy = message.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("markdown-code-copy"));
            var clipboard = window.Clipboard!;
            message.SelectAll();
            await message.CopySelectionAsync();
            await Assert.That(await clipboard.TryGetTextAsync()).Contains("secret code");

            await clipboard.SetTextAsync("sentinel");
            _ = MarkdownClipboard.InOrder(() => unblock.Task);
            var pending = message.CopySelectionAsync();
            codeCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            access.OnNext(SessionAccessState.Denied);
            unblock.SetResult();
            await pending;
            await MarkdownClipboard.InOrder(() => Task.CompletedTask);
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("sentinel");
            await Assert.That(codeCopy.Content).IsNotEqualTo("Copied");
        } finally {
            unblock.TrySetResult();
            window.Close();
            await chat.TeardownAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_code_copy_in_a_readable_transcript_writes_the_code() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("code-copy.jsonl", [Reply("Before\\n\\n```\\nreadable code\\n```")]));
            var message = host.View.GetVisualDescendants().OfType<MarkdownView>().First(m => m.DataContext is AssistantTextItem);
            var codeCopy = message.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("markdown-code-copy"));
            var clipboard = host.Window.Clipboard!;
            await clipboard.SetTextAsync("sentinel");

            codeCopy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await MarkdownClipboard.InOrder(() => Task.CompletedTask);
            Dispatcher.UIThread.RunJobs();
            await Assert.That((await clipboard.TryGetTextAsync())?.TrimEnd()).IsEqualTo("readable code");
            await Assert.That(codeCopy.Content).IsEqualTo("Copied");
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Transcript_selection_stops_copying_when_the_signed_in_account_changes() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        using var signedIn = new BehaviorSubject<string?>("first@example.test");
        using var cache = new RemoteTranscriptCache(signedIn, Observable.Never<(string, SessionAccessState)>());
        var events = new FakeSessionEvents([
            RemoteFixtures.Event(0, CanonicalEventTypes.AssistantTextGenerated, """{"content":"First"}"""),
            RemoteFixtures.Event(1, CanonicalEventTypes.UserMessageReceived, """{"content":"Second"}"""),
        ]);
        var chat = new ChatTabViewModel("a1", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(),
            key => new RemoteTranscriptFeed(key, "gemini", access, events.Reader, lane, time, _ => { }, cache: cache, prefetch: 0),
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        try {
            window.Show();
            await WaitUntilAsync(() => chat.Items.Count == 2, what: "the remote transcript");
            Dispatcher.UIThread.RunJobs();
            var first = chat.Items.OfType<AssistantTextItem>().Single();
            var last = chat.Items.OfType<UserTurnItem>().Single();
            chat.Selection.Set(ChatSelection.Point.At(first, "First", 0), ChatSelection.Point.At(last, "Second", 6));
            await Assert.That(chat.Selection.CopyText()).IsEqualTo("First\nSecond");

            signedIn.OnNext("second@example.test");
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("sentinel");
            if (view.TranscriptSelectionCopy() is { } copy) await copy;
            await Assert.That(await clipboard.TryGetTextAsync()).IsEqualTo("sentinel");
            await Assert.That(chat.Selection.CopyText()).IsNull();
        } finally {
            window.Close();
            await chat.TeardownAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Shift_arrow_keeps_the_selection_end_clear_of_the_glass_composer() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new(DesktopDensity.Compact));
            var path = Tmp.CreateFile("glass-selection.jsonl",
                Enumerable.Range(1, 80).Select(i => UserLine.Replace("hello", $"Glass line {i}")).ToArray());
            await host.LoadAsync(path);
            host.Window.Classes.Add(DesktopModernChrome.GlassClass);
            host.Settle();
            var bottomInset = host.View.FindControl<Border>("ComposerBand")!.Bounds.Height;
            await Assert.That(bottomInset).IsGreaterThan(0);
            var reader = host.Scroll.TranslatePoint(new Point(host.Scroll.Bounds.Width / 2, 100), host.Window)!.Value;
            for (var notch = 0; notch < 40 && host.Scroll.Offset.Y > 0; notch++) {
                host.Window.MouseWheel(reader, new Vector(0, 10));
                host.Settle();
            }
            await Assert.That(host.Scroll.Offset.Y).IsEqualTo(0);
            PaneCycle.Attach(host.Window);
            host.Composer.Focus();
            host.Window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.Shift);
            host.Settle();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            for (var step = 0; step < 40; step++) {
                host.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Shift);
                host.Settle();
                var focus = host.Chat.Selection.Focus;
                await Assert.That(focus).IsNotNull();
                var row = list.ContainerFromIndex(host.Chat.Selection.IndexOf(focus!.Value)) as Control;
                await Assert.That(row).IsNotNull();
                var caret = ChatSelectionOverlay.Caret(row!, focus.Value, host.Scroll);
                await Assert.That(caret).IsNotNull();
                await Assert.That(caret!.Value.Bottom).IsLessThanOrEqualTo(host.Scroll.Viewport.Height - bottomInset + 0.5);
            }
            await Assert.That(host.Scroll.Offset.Y).IsGreaterThan(0);
        } finally {
            host.Window.Classes.Remove(DesktopModernChrome.GlassClass);
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Shift_arrow_into_a_tall_message_above_the_view_reveals_the_selection_end() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            var tall = string.Join("\\n\\n", Enumerable.Range(1, 80).Select(i => $"Tall paragraph {i}"));
            var path = Tmp.CreateFile("tall-selection.jsonl", [
                UserLine.Replace("hello", "Opening prompt"),
                Reply(tall),
                UserLine.Replace("hello", "Closing prompt"),
                .. Enumerable.Range(1, 30).Select(i => Reply($"After {i}")),
            ]);
            await host.LoadAsync(path);
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var closing = host.Chat.Items.OfType<UserTurnItem>().Single(t => t.Text == "Closing prompt");
            var index = host.Chat.Items.IndexOf(closing);
            for (var attempt = 0; attempt < 5; attempt++) {
                list.ScrollIntoView(index);
                host.Settle();
                if (list.ContainerFromIndex(index) is Control row && ChatSelectionOverlay.BoundsIn(row, host.Scroll) is { } bounds) {
                    host.Scroll.Offset += new Vector(0, bounds.Top);
                    host.Settle();
                }
            }
            var text = host.Chat.Selection.Read(closing);
            var start = ChatSelection.Point.At(closing, text, 0, index);
            host.Chat.Selection.Set(start, start);
            list.Focus();
            host.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
            host.Settle();

            var focus = host.Chat.Selection.Focus!.Value;
            await Assert.That(focus.Row).IsTypeOf<AssistantTextItem>();
            var container = (Control)list.ContainerFromIndex(host.Chat.Selection.IndexOf(focus))!;
            var caret = ChatSelectionOverlay.Caret(container, focus, host.Scroll);
            await Assert.That(caret).IsNotNull();
            await Assert.That(caret!.Value.Top).IsGreaterThanOrEqualTo(-0.5);
            await Assert.That(caret.Value.Bottom).IsLessThanOrEqualTo(host.Scroll.Viewport.Height + 0.5);
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_paragraph_with_a_github_link_chip_maps_points_across_the_chip() => RunOnUiAsync(async () => {
        const string pull = "https://github.com/kurrent-io/kcap/pull/2625";
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            var path = Tmp.CreateFile("chip-selection.jsonl", [Reply($"Opened {pull} for review.")]);
            await host.LoadAsync(path);
            var reply = host.Chat.Items.OfType<AssistantTextItem>().Single();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var index = host.Chat.Items.IndexOf(reply);
            var container = (Control)list.ContainerFromIndex(index)!;
            var text = host.Chat.Selection.Read(reply);
            await Assert.That(text).IsEqualTo($"Opened {pull} for review.");
            var block = host.View.GetVisualDescendants().OfType<MarkdownView>()
                .Single(c => c.IsEffectivelyVisible && ReferenceEquals(c.DataContext, reply)).SelectionBlocks().First().Block;

            Point At(int native) {
                var rect = block.TextLayout.HitTestTextPosition(native);
                return block.TranslatePoint(new Point(rect.X + block.Padding.Left + 0.1, rect.Center.Y + block.Padding.Top), host.Scroll)!.Value;
            }
            var afterChip = "Opened ".Length + 1;
            var hit = ChatSelectionOverlay.Hit(container, reply, text, host.Scroll, At(afterChip), index, out _);
            await Assert.That(hit?.Offset).IsEqualTo(text.IndexOf(" for review", StringComparison.Ordinal));

            var end = ChatSelection.Point.At(reply, text, text.Length, index);
            var caret = ChatSelectionOverlay.Caret(container, end, host.Scroll);
            await Assert.That(caret).IsNotNull();
            await Assert.That(Math.Abs(caret!.Value.X - At(afterChip + " for review".Length).X)).IsLessThan(20);

            // The keyboard takes the chip as one unit, as it shows.
            var beforeChip = ChatSelection.Point.At(reply, text, "Opened ".Length, index);
            host.Chat.Selection.Set(beforeChip, beforeChip);
            list.Focus();
            host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
            host.Settle();
            await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo(pull);
            host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
            host.Settle();
            await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo(pull + " ");
            host.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
            host.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
            host.Settle();
            await Assert.That(host.Chat.Selection.Focus?.Offset).IsEqualTo("Opened ".Length);
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Shell_output_that_reads_like_its_heading_is_still_selectable() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("output-heading.jsonl", [
                """{"type":"user","message":{"content":"<bash-input>echo Output</bash-input>"}}""",
                """{"type":"user","message":{"content":"<bash-stdout>Output</bash-stdout><bash-stderr></bash-stderr>"}}""",
            ]));
            var shell = host.Chat.Items.OfType<ShellCommandItem>().Single();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var index = host.Chat.Items.IndexOf(shell);
            var container = (Control)list.ContainerFromIndex(index)!;
            var text = host.Chat.Selection.Read(shell);
            await Assert.That(text).IsEqualTo("! echo Output\nOutput");
            var output = container.GetVisualDescendants().OfType<SelectableTextBlock>().Single(b => b.IsEffectivelyVisible && b.Text == "Output");
            var rect = output.TextLayout.HitTestTextPosition(3);
            var point = output.TranslatePoint(new Point(rect.X + output.Padding.Left + 0.1, rect.Center.Y + output.Padding.Top), host.Scroll)!.Value;

            var hit = ChatSelectionOverlay.Hit(container, shell, text, host.Scroll, point, index, out _);
            await Assert.That(hit?.Offset).IsEqualTo(text.LastIndexOf("Output", StringComparison.Ordinal) + 3);
            var caret = ChatSelectionOverlay.Caret(container, ChatSelection.Point.At(shell, text, text.Length, index), host.Scroll);
            var bounds = ChatSelectionOverlay.BoundsIn(output, host.Scroll)!.Value;
            await Assert.That(caret!.Value.Center.Y).IsBetween(bounds.Top, bounds.Bottom);
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_drag_from_a_command_reaches_output_that_arrived_after_the_press() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            var path = Tmp.CreateFile("late-output.jsonl", ["""{"type":"user","message":{"content":"<bash-input>ls</bash-input>"}}"""]);
            await host.LoadAsync(path);
            var shell = host.Chat.Items.OfType<ShellCommandItem>().Single();
            Point At(SelectableTextBlock block, int offset) {
                var rect = block.TextLayout.HitTestTextPosition(offset);
                return block.TranslatePoint(new Point(rect.X + block.Padding.Left + 0.1, rect.Center.Y + block.Padding.Top), host.Window)!.Value;
            }
            SelectableTextBlock Block(string text) => host.View.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(b => b.IsEffectivelyVisible && b.Text == text);
            var press = At(Block("! ls"), "! ls".Length);
            host.Window.MouseMove(press);
            host.Window.MouseDown(press, MouseButton.Left);

            await host.AppendLinesAndTickAsync(path, """{"type":"user","message":{"content":"<bash-stdout>file.txt</bash-stdout><bash-stderr></bash-stderr>"}}""");
            host.Settle();
            var into = At(Block("file.txt"), 4);
            host.Window.MouseMove(into, RawInputModifiers.LeftMouseButton);
            host.Window.MouseUp(into, MouseButton.Left);
            host.Settle();
            await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo("\nfile");
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_collapsed_thinking_row_is_selected_by_its_heading() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("collapsed-thinking.jsonl", [ThinkingLine]));
            var thinking = host.Chat.Items.OfType<AssistantThinkingItem>().Single();
            if (thinking.IsExpanded) thinking.Toggle();
            host.Settle();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var index = host.Chat.Items.IndexOf(thinking);
            var container = (Control)list.ContainerFromIndex(index)!;
            var text = host.Chat.Selection.Read(thinking);
            await Assert.That(text).IsEqualTo(thinking.HeaderLabel);

            var caret = ChatSelectionOverlay.Caret(container, ChatSelection.Point.At(thinking, text, text.Length, index), host.Scroll);
            await Assert.That(caret).IsNotNull();
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Shift_arrow_steps_over_a_link_chip_whose_row_has_scrolled_away() => RunOnUiAsync(async () => {
        const string pull = "https://github.com/kurrent-io/kcap/pull/2625";
        var reading = new DesktopReadingResources(Application.Current!);
        var host = new Host(marks: false);
        try {
            reading.Apply(new());
            await host.LoadAsync(Tmp.CreateFile("chip-away.jsonl", [Reply($"Opened {pull} for review."), .. Enumerable.Repeat(UserLine, 150)]));
            var reply = host.Chat.Items.OfType<AssistantTextItem>().Single();
            var list = host.View.FindControl<ItemsControl>("ChatItems")!;
            var index = host.Chat.Items.IndexOf(reply);
            await Assert.That(list.ContainerFromIndex(index)).IsNull();
            var text = host.Chat.Selection.Read(reply);
            var beforeChip = ChatSelection.Point.At(reply, text, "Opened ".Length, index);
            host.Chat.Selection.Set(beforeChip, beforeChip);
            list.Focus();
            host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
            host.Settle();
            await Assert.That(host.Chat.Selection.CopyText()).IsEqualTo(pull);
        } finally {
            await CloseSelectionHostAsync(host, reading);
        }
    });

    static async Task CloseSelectionHostAsync(Host host, DesktopReadingResources reading) {
        try {
            await host.CloseAsync();
        } finally {
            AppearanceScope.ResetReading(reading);
        }
    }
}
