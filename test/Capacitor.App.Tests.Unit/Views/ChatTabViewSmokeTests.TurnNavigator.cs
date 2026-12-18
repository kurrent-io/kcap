using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

public partial class ChatTabViewSmokeTests {
    static ChatTurnNavigator Navigator(ChatTabView view) => view.GetVisualDescendants().OfType<ChatTurnNavigator>().Single();
    static ChatTurnOutlineToggle OutlineToggle(ChatTurnNavigator navigator) => navigator.FindControl<ChatTurnOutlineToggle>("OutlineToggle")!;
    static ListBox TurnOutline(ChatTurnNavigator navigator) => navigator.FindControl<ListBox>("TurnList")!;

    static void TurnPreview(bool enabled) {
        var resources = Application.Current!.Resources;
        if (enabled) resources[ChatTabView.TurnNavigatorResource] = true;
        else resources.Remove(ChatTabView.TurnNavigatorResource);
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Navigator_keeps_the_thumb_and_inspector_divider_operable_in_the_workspace() => RunOnUiAsync(async () => {
        var reading = new DesktopReadingResources(Application.Current!);
        reading.Apply(new DesktopAppearancePreferences());
        try {
            await using var scene = await DocsShotScenes.MainWindowAsync(arrange: vm => {
                var chat = ((WorkspaceViewModel)vm.CurrentWorkspace!).Chat!;
                var rows = (Avalonia.Collections.AvaloniaList<ChatItemViewModel>)chat.Items;
                rows.AddRange(Enumerable.Range(1, 160).Select(i => new UserTurnItem($"Compare retry policy {i}")));
                return Task.CompletedTask;
            });
            var window = scene.Window;
            window.Width = 1400;
            window.Height = 760;
            window.Show();
            void Present() {
                for (var frame = 0; frame < 3; frame++) {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
            }
            Point Center(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            void Drag(Point origin, Vector delta) {
                window.MouseMove(origin);
                window.MouseDown(origin, MouseButton.Left);
                window.MouseMove(origin + delta);
                window.MouseUp(origin + delta, MouseButton.Left);
                Present();
            }

            Present();
            var workspace = window.GetVisualDescendants().OfType<WorkspaceView>().Single();
            var splitter = workspace.FindControl<GridSplitter>("ContextSplitter")!;
            var chatView = workspace.GetVisualDescendants().OfType<ChatTabView>().Single();
            var scroll = chatView.GetVisualDescendants().OfType<ScrollViewer>().Single(x => x.Name == "ChatScroll");
            var bar = scroll.GetTemplateDescendants().OfType<ScrollBar>().Single(x => x.Orientation == Orientation.Vertical);
            var thumb = bar.GetTemplateDescendants().OfType<Thumb>().Single();
            await Assert.That(splitter.IsEffectivelyVisible).IsTrue();
            var oldOffset = scroll.Offset.Y;
            Drag(Center(thumb), new Vector(0, -75));
            await Assert.That(scroll.Offset.Y).IsLessThan(oldOffset);

            TurnPreview(true);
            Present();
            var pane = ((MainWindow)window).Panes;
            var width = pane.ContextWidth;
            // The map takes the native bar's place, and dragging its viewport outline scrolls as the thumb did.
            await Assert.That(bar.IsEffectivelyVisible).IsFalse();
            var navigator = Navigator(chatView);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            var viewport = map.Viewport()!.Value;
            var grab = map.TranslatePoint(new Point(map.Bounds.Width / 2, viewport.Top + viewport.Height / 2), window)!.Value;
            oldOffset = scroll.Offset.Y;
            Drag(grab, new Vector(0, -55));
            await Assert.That(scroll.Offset.Y).IsLessThan(oldOffset);
            await Assert.That(pane.ContextWidth).IsEqualTo(width);
            oldOffset = scroll.Offset.Y;
            window.MouseWheel(grab, new Vector(0, 1));
            Present();
            await Assert.That(scroll.Offset.Y).IsLessThan(oldOffset);

            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Present();
            await Assert.That(TurnOutline(navigator).IsKeyboardFocusWithin).IsTrue();
            window.KeyPressQwerty(PhysicalKey.F6, RawInputModifiers.None);
            Present();
            var composer = chatView.FindControl<Grid>("ComposerColumn")!;
            await Assert.That(composer.IsKeyboardFocusWithin).IsTrue();
            await Assert.That(TurnOutline(navigator).IsEffectivelyVisible).IsFalse();

            Drag(Center(splitter), new Vector(-35, 0));
            await Assert.That(pane.ContextWidth).IsGreaterThan(width);
            await Assert.That(chatView.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(x => x.Name == "ChatScroll")).IsSameReferenceAs(scroll);
        } finally {
            TurnPreview(false);
            AppearanceScope.ResetReading(reading);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Navigator_replaces_the_scrollbar_and_can_be_disabled_while_open() => RunOnUiAsync(async () => {
        var app = Application.Current!;
        // Taken before the host's window activates, which applies the platform's own setting.
        var hadScrollbarPreference = app.Resources.TryGetValue(DesktopScrollbarPreference.ResourceKey, out var scrollbarPreference);
        var host = new Host(marks: false);
        var reading = new DesktopReadingResources(app);
        var palette = new DesktopPalette(app);
        try {
            app.Resources[DesktopScrollbarPreference.ResourceKey] = true;
            await host.AttachAsync(Tmp.CreateFile("navigator.jsonl", string.Join('\n', UnevenHistory()) + "\n"));
            host.Chat.ComposerText = "Synthetic draft";
            await Assert.That(host.View.GetVisualDescendants().OfType<ChatTurnNavigator>().Any()).IsFalse();
            var original = host.Scroll;
            await Assert.That(original.AllowAutoHide).IsTrue();

            palette.TryApply(DesktopTheme.Light);
            reading.Apply(new DesktopAppearancePreferences(DesktopDensity.Compact));
            // Applying a reading layout reads the platform's scrollbar setting again.
            app.Resources[DesktopScrollbarPreference.ResourceKey] = true;
            ReducedMotion.OverrideForTesting(true);
            TurnPreview(true);
            host.Settle();
            var navigator = Navigator(host.View);
            var button = OutlineToggle(navigator);
            var disclosure = ControlAutomationPeer.CreatePeerForElement(button).GetProvider<IExpandCollapseProvider>()!;
            await Assert.That(disclosure.ExpandCollapseState).IsEqualTo(ExpandCollapseState.Collapsed);
            button.Focus(NavigationMethod.Tab);
            disclosure.Expand();
            host.Settle();
            await Assert.That(TurnOutline(navigator).IsEffectivelyVisible).IsTrue();
            await Assert.That(disclosure.ExpandCollapseState).IsEqualTo(ExpandCollapseState.Expanded);
            disclosure.Collapse();
            host.Settle();
            await Assert.That(button.IsFocused).IsTrue();
            await Assert.That(disclosure.ExpandCollapseState).IsEqualTo(ExpandCollapseState.Collapsed);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            var bar = original.GetTemplateDescendants().OfType<ScrollBar>().Single(x => x.Orientation == Orientation.Vertical);
            await Assert.That(bar.IsEffectivelyVisible).IsFalse();
            var panel = host.View.NavigatorPanel!;
            int VisibleRow() => panel.ProjectedRowAt(original.Offset.Y);

            // Dragging the viewport outline keeps it under the pointer where it was grabbed.
            var initialRow = VisibleRow();
            var outline = map.Viewport()!.Value;
            var grab = map.TranslatePoint(new Point(map.Bounds.Width / 2, outline.Top + 2), host.Window)!.Value;
            host.Window.MouseMove(grab);
            host.Window.MouseDown(grab, MouseButton.Left);
            host.Window.MouseMove(grab.WithY(grab.Y - 40));
            host.Settle();
            await Assert.That(map.Viewport()!.Value.Top).IsEqualTo(outline.Top - 40).Within(1);
            await Assert.That(navigator.FindControl<Border>("TurnPeek")!.IsEffectivelyVisible).IsFalse();
            host.Window.MouseUp(grab.WithY(grab.Y - 40), MouseButton.Left);
            host.Settle();
            var draggedRow = VisibleRow();
            await Assert.That(draggedRow).IsLessThan(initialRow);
            await Assert.That(TurnOutline(navigator).IsEffectivelyVisible).IsFalse();

            // A drag that starts outside the outline centres it on the pointer.
            var mapOrigin = map.TranslatePoint(default, host.Window)!.Value;
            var low = mapOrigin + new Vector(map.Bounds.Width / 2, map.Bounds.Height - 8);
            var high = low.WithY(low.Y - 30);
            host.Window.MouseMove(low);
            host.Window.MouseDown(low, MouseButton.Left);
            host.Window.MouseMove(high);
            host.Window.MouseUp(high, MouseButton.Left);
            host.Settle();
            var centred = map.Viewport()!.Value;
            await Assert.That(centred.Top + centred.Height / 2).IsEqualTo(high.Y - mapOrigin.Y).Within(1);
            await Assert.That(VisibleRow()).IsGreaterThan(draggedRow);

            var composer = host.View.FindControl<TextBox>("ComposerInput")!;
            composer.Focus();
            var mapCenter = PresentAndLocate(host, map);
            var probe = mapCenter.WithY(mapCenter.Y - map.Bounds.Height / 4);
            host.Window.MouseMove(probe);
            host.Settle();
            await Assert.That(map.IsWide).IsTrue();
            await Assert.That(TurnOutline(navigator).IsEffectivelyVisible).IsFalse();
            var before = original.Offset.Y;
            var animationFrames = 0;
            host.View.RequestSmoothFrame = (_, _) => animationFrames++;
            host.Window.MouseWheel(probe, new Vector(0, 1));
            host.Settle();
            await Assert.That(original.Offset.Y).IsLessThan(before - 40);
            await Assert.That(animationFrames).IsEqualTo(0);

            // The preview names the turn under the pointer, and a click on the map jumps straight to it.
            host.Window.MouseMove(probe);
            host.Settle();
            var peek = navigator.FindControl<Border>("TurnPeek")!;
            await Assert.That(peek.IsEffectivelyVisible).IsTrue();
            // A press cancelled off the map leaves no preview behind.
            host.Window.MouseDown(probe, MouseButton.Left);
            host.Window.MouseMove(probe.WithX(probe.X - 80));
            host.Window.MouseUp(probe.WithX(probe.X - 80), MouseButton.Left);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();
            await Assert.That(map.IsWide).IsFalse();
            host.Window.MouseMove(probe);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsTrue();
            var hovered = map.Index!.Starts[map.Hovered];
            // A mark covering several turns says how many more it holds than the one it names.
            var more = map.StartsInMark(map.Hovered) - 1;
            await Assert.That(navigator.FindControl<TextBlock>("PeekTitle")!.Text)
                .IsEqualTo(more > 0 ? $"{hovered.Title} · {more} more here" : hovered.Title);
            // The preview sits just left of the gutter, centred on the pointer wherever it moves.
            var gutter = navigator.FindControl<Border>("GutterChrome")!;
            foreach (var at in new[] { probe.WithY(probe.Y + 60), probe }) {
                host.Window.MouseMove(at);
                host.Settle();
                var peekTop = peek.TranslatePoint(default, host.Window)!.Value;
                await Assert.That(peekTop.Y + peek.Bounds.Height / 2).IsEqualTo(at.Y).Within(1);
                await Assert.That(peekTop.X + peek.Bounds.Width).IsLessThanOrEqualTo(gutter.TranslatePoint(default, host.Window)!.Value.X);
            }
            int[] TurnsAlongMap() => Enumerable.Range(0, (int)map.Bounds.Height).Select(y => map.DestinationAt(new Point(1, y + 0.5))).ToArray();
            var turnsBeforeJump = TurnsAlongMap();
            host.Window.MouseDown(probe, MouseButton.Left);
            host.Window.MouseUp(probe, MouseButton.Left);
            host.Settle();
            // Rows the jump measured leave every mark where it was while the pointer is still on the map.
            await Assert.That(TurnsAlongMap()).IsEquivalentTo(turnsBeforeJump, CollectionOrdering.Matching);
            // The pill opens at the mark that was clicked.
            var clickedOnMap = probe.Y - map.TranslatePoint(default, host.Window)!.Value.Y;
            await Assert.That(clickedOnMap - map.Viewport()!.Value.Top).IsBetween(0, 24);
            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            var landed = items.ContainerFromItem(hovered.Row)?.TranslatePoint(default, original)?.Y;
            await Assert.That(landed).IsNotNull();
            await Assert.That(landed!.Value).IsBetween(0, 16);
            await Assert.That(TurnOutline(navigator).IsEffectivelyVisible).IsFalse();
            await Assert.That(composer.IsFocused).IsTrue();

            // A click on the viewport pill lists the turns instead, and Escape hands focus back to the composer.
            var pill = map.Viewport()!.Value;
            // The turn just reached keeps its mark inside the pill, and scrolling neither drops nor adds a mark.
            using (var frame = new DrawingGroup().Open()) map.Render(frame);
            await Assert.That(map.MarkYs.Any(y => y >= pill.Top && y <= pill.Top + pill.Height)).IsTrue();
            var marksAtJump = map.MarkYs.ToArray();
            for (var step = 0; step < 6; step++) {
                host.Window.MouseWheel(probe, new Vector(0, step < 3 ? -0.25 : 0.25));
                host.Settle();
                using var frame = new DrawingGroup().Open();
                map.Render(frame);
                await Assert.That(map.MarkYs.Count).IsEqualTo(marksAtJump.Length);
                await Assert.That(map.MarkYs.Zip(marksAtJump, (now, before) => Math.Abs(now - before)).Max()).IsLessThan(0.5);
            }
            pill = map.Viewport()!.Value;
            var onPill = map.TranslatePoint(new Point(map.Bounds.Width / 2, pill.Top + pill.Height / 2), host.Window)!.Value;
            var landedOffset = original.Offset.Y;
            host.Window.MouseMove(onPill);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();
            await Assert.That(ToolTip.GetTip(map) as string).Contains(ShortcutLabels.TurnOutline);
            host.Window.MouseDown(onPill, MouseButton.Left);
            host.Window.MouseUp(onPill, MouseButton.Left);
            host.Settle();
            await Assert.That(TurnOutline(navigator).IsKeyboardFocusWithin).IsTrue();
            await Assert.That(((ChatTurnOutlineEntry)TurnOutline(navigator).SelectedItem!).IsCurrent).IsTrue();
            // It opens level with the click rather than pinned to the top.
            var popover = navigator.FindControl<Border>("TurnOutline")!;
            var popoverTop = popover.TranslatePoint(default, host.Window)!.Value.Y;
            await Assert.That(onPill.Y).IsBetween(popoverTop, popoverTop + popover.Bounds.Height);
            await Assert.That(original.Offset.Y).IsEqualTo(landedOffset).Within(0.5);
            host.Press(PhysicalKey.Escape);
            await Assert.That(TurnOutline(navigator).IsEffectivelyVisible).IsFalse();
            await Assert.That(composer.IsFocused).IsTrue();

            // Pointing anywhere in a mark's bucket highlights that mark, not a neighbour's; the pill highlights none.
            var mapTop = mapCenter.Y - map.Bounds.Height / 2;
            var pointedMarks = 0;
            for (var y = 0.5; y < map.Bounds.Height; y++) {
                host.Window.MouseMove(new Point(mapCenter.X, mapTop + y));
                using (var frame = new DrawingGroup().Open()) map.Render(frame);
                if (map.OnPill(new Point(map.Bounds.Width / 2, y))) {
                    await Assert.That(map.HighlightedY).IsNull();
                    continue;
                }
                var bucket = map.BucketAt(y);
                if (map.MarkYs.Where(mark => map.BucketAt(mark) == bucket).Select(mark => (double?)mark).FirstOrDefault() is not { } marked)
                    continue;
                await Assert.That(map.HighlightedY).IsEqualTo(marked);
                pointedMarks++;
            }
            await Assert.That(pointedMarks).IsGreaterThan(0);
            host.Window.MouseMove(new Point(4, 4));
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();

            // The outline opens on the turn being read.
            button.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            var list = TurnOutline(navigator);
            await Assert.That(list.IsEffectivelyVisible).IsTrue();
            var current = (ChatTurnOutlineEntry)list.SelectedItem!;
            await Assert.That(current.IsCurrent).IsTrue();
            await Assert.That(current.Destination!.Row).IsSameReferenceAs(hovered.Row);
            await Assert.That(list.Items.OfType<ChatTurnOutlineEntry>().Count(entry => entry.IsCurrent)).IsEqualTo(1);
            var selected = list.SelectedIndex;
            host.Press(PhysicalKey.ArrowUp);
            await Assert.That(list.SelectedIndex).IsEqualTo(selected - 1);
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(list.SelectedIndex).IsEqualTo(selected);
            var target = (ChatTurnOutlineEntry)list.Items[selected - 1]!;
            Click(host, list.ContainerFromIndex(selected - 1)!);
            await Assert.That(list.IsEffectivelyVisible).IsFalse();
            await Assert.That(host.View.NavigatorTranscript.ContainerFromItem(target.Destination!.Row)).IsNotNull();
            button.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            await Assert.That(list.IsKeyboardFocusWithin).IsTrue();
            host.Press(PhysicalKey.Escape);
            await Assert.That(button.IsFocused).IsTrue();
            await Assert.That(list.IsEffectivelyVisible).IsFalse();
            await Assert.That(disclosure.ExpandCollapseState).IsEqualTo(ExpandCollapseState.Collapsed);
            host.Press(PhysicalKey.Enter);
            host.Press(PhysicalKey.Tab);
            await Assert.That(navigator.HasFocus).IsFalse();

            button.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            var readingRow = host.View.NavigatorPanel!.GetReadingAnchor()?.Row;
            await Assert.That(readingRow).IsNotNull();
            TurnPreview(false);
            host.Settle();
            await Assert.That(host.View.GetVisualDescendants().OfType<ChatTurnNavigator>().Any()).IsFalse();
            await Assert.That(host.Scroll).IsSameReferenceAs(original);
            await Assert.That(original.AllowAutoHide).IsTrue();
            await Assert.That(original.VerticalScrollBarVisibility).IsEqualTo(ScrollBarVisibility.Auto);
            await Assert.That(disclosure.ExpandCollapseState).IsEqualTo(ExpandCollapseState.Collapsed);
            app.Resources[DesktopScrollbarPreference.ResourceKey] = false;
            host.Settle();
            await Assert.That(bar.AllowAutoHide).IsFalse();
            await Assert.That(host.Window.FocusManager.GetFocusedElement()).IsNotNull();
            await Assert.That(host.View.NavigatorPanel.GetReadingAnchor()?.Row).IsSameReferenceAs(readingRow);
            await Assert.That(host.Chat.ComposerText).IsEqualTo("Synthetic draft");
        } finally {
            TurnPreview(false);
            ReducedMotion.OverrideForTesting(null);
            AppearanceScope.ResetReading(reading);
            palette.TryApply(DesktopTheme.Light);
            await host.CloseAsync();
            if (hadScrollbarPreference) app.Resources[DesktopScrollbarPreference.ResourceKey] = scrollbarPreference;
            else app.Resources.Remove(DesktopScrollbarPreference.ResourceKey);
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Navigator_bounds_10000_streaming_rows_and_keeps_a_keyboard_jump_aligned() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        var app = Application.Current!;
        var reading = new DesktopReadingResources(app);
        var palette = new DesktopPalette(app);
        try {
            palette.TryApply(DesktopTheme.Dark);
            reading.Apply(new DesktopAppearancePreferences());
            TurnPreview(true);
            var lines = Enumerable.Range(1, 5000).SelectMany(i => new[] {
                UserLine.Replace("hello", $"Synthetic prompt {i}"), AssistantLinkLine,
            });
            var path = Tmp.CreateFile("stream.jsonl", string.Join('\n', lines) + "\n");
            await host.LoadAsync(path);
            await Assert.That(host.Chat.Items.Count).IsEqualTo(10000);
            var navigator = Navigator(host.View);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            // A pill held to its minimum height still reaches the end of a long transcript when it is dragged
            // down until it stops.
            Point PillCentre() {
                var pill = map.Viewport()!.Value;
                return map.TranslatePoint(new Point(map.Bounds.Width / 2, pill.Top + pill.Height / 2), host.Window)!.Value;
            }
            var grip = PillCentre();
            host.Window.MouseMove(grip);
            host.Window.MouseDown(grip, MouseButton.Left);
            grip = grip.WithY(grip.Y - map.Bounds.Height / 2);
            host.Window.MouseMove(grip);
            host.Window.MouseUp(grip, MouseButton.Left);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsLessThan(host.Scroll.ScrollBarMaximum.Y - 100);
            grip = PillCentre();
            host.Window.MouseMove(grip);
            host.Window.MouseDown(grip, MouseButton.Left);
            for (var step = 0; step < 400; step++) {
                var before = map.Viewport()!.Value.Top;
                grip = grip.WithY(grip.Y + 1);
                host.Window.MouseMove(grip);
                host.Settle();
                if (step > 3 && map.Viewport()!.Value.Top == before) break;
            }
            host.Window.MouseUp(grip, MouseButton.Left);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsGreaterThanOrEqualTo(host.Scroll.ScrollBarMaximum.Y - 1);
            var button = OutlineToggle(navigator);
            button.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            var list = TurnOutline(navigator);
            host.Press(PhysicalKey.End);
            await Assert.That(list.ItemCount).IsEqualTo(5000);
            await Assert.That(list.GetRealizedContainers().Count()).IsLessThan(40);
            var last = (ChatTurnOutlineEntry)list.SelectedItem!;
            await Assert.That(last.Detail).IsEqualTo("Synthetic prompt 5000");
            host.Press(PhysicalKey.Home);
            host.Press(PhysicalKey.ArrowDown);
            var second = (ChatTurnOutlineEntry)list.SelectedItem!;
            await Assert.That(second.Detail).IsEqualTo("Synthetic prompt 2");
            var peer = ControlAutomationPeer.CreatePeerForElement(list.ContainerFromIndex(list.SelectedIndex)!);
            await Assert.That(peer.GetName()).Contains("Synthetic prompt 2");
            await Assert.That(peer.GetProvider<IInvokeProvider>()).IsNotNull();
            host.Press(PhysicalKey.Enter);
            host.Settle();

            var items = host.View.FindControl<ItemsControl>("ChatItems")!;
            double? TargetY() => items.ContainerFromItem(second.Destination!.Row)?.TranslatePoint(default, host.Scroll)?.Y;
            var y = TargetY();
            await Assert.That(y).IsNotNull();
            await Assert.That(y!.Value).IsBetween(0, 16);
            for (var batch = 0; batch < 3; batch++)
                await host.AppendAndTickAsync(path, 16);
            host.Settle();
            await Assert.That(host.Chat.Items.Count).IsEqualTo(10048);
            await Assert.That(Math.Abs(TargetY()!.Value - y.Value)).IsLessThanOrEqualTo(8);
            using var draw = new DrawingGroup().Open();
            map.Render(draw);
            await Assert.That(map.MarkYs.Count).IsBetween(1, ChatTurnMap.MaxBuckets);

            button.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            host.Press(PhysicalKey.End);
            await Assert.That(list.ItemCount).IsEqualTo(5048);
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsGreaterThan(host.Scroll.Extent.Height / 2);
            await Assert.That(items.GetRealizedContainers().Count()).IsLessThan(60);
        } finally {
            TurnPreview(false);
            AppearanceScope.ResetReading(reading);
            palette.TryApply(DesktopTheme.Light);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Paging_to_the_bottom_after_a_navigator_jump_follows_new_output_again() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            ReducedMotion.OverrideForTesting(true);
            TurnPreview(true);
            var lines = Enumerable.Range(1, 40).SelectMany(i => new[] { UserLine.Replace("hello", $"Prompt {i}"), AssistantLinkLine });
            var path = Tmp.CreateFile("hold.jsonl", string.Join('\n', lines) + "\n");
            await host.LoadAsync(path);
            var navigator = Navigator(host.View);
            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            host.Press(PhysicalKey.Home);
            host.Press(PhysicalKey.Enter);
            host.Settle();
            // The capsule's end takes over from the floating jump to the latest output.
            var jump = navigator.FindControl<Button>("LatestButton")!;
            await Assert.That(jump.IsEffectivelyVisible).IsTrue();
            await Assert.That(host.View.FindControl<Button>("JumpToLatest")!.IsVisible).IsFalse();
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            var mapHeight = map.Bounds.Height;
            Click(host, jump);
            await Assert.That(host.Scroll.Offset.Y).IsGreaterThanOrEqualTo(host.Scroll.ScrollBarMaximum.Y - 2);
            await Assert.That(jump.IsEffectivelyVisible).IsFalse();
            await Assert.That(map.Bounds.Height).IsEqualTo(mapHeight);

            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            host.Press(PhysicalKey.Home);
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(jump.IsEffectivelyVisible).IsTrue();

            host.View.FindControl<TextBox>("ComposerInput")!.Focus();
            for (var page = 0; page < 60 && jump.IsVisible; page++) {
                host.Press(PhysicalKey.PageDown);
                host.Settle();
            }
            await Assert.That(jump.IsVisible).IsFalse();
            var rowsBefore = host.Chat.Items.Count;
            await host.AppendAndTickAsync(path, 8);
            host.Settle();
            await Assert.That(host.Chat.Items.Count).IsGreaterThan(rowsBefore);
            await Assert.That(host.Scroll.Offset.Y).IsGreaterThanOrEqualTo(host.Scroll.ScrollBarMaximum.Y - 2);
        } finally {
            TurnPreview(false);
            ReducedMotion.OverrideForTesting(null);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_navigator_jump_shows_the_focus_ring_after_a_key_press_and_not_after_a_click() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            ReducedMotion.OverrideForTesting(true);
            TurnPreview(true);
            var lines = Enumerable.Range(1, 40).SelectMany(i => new[] { UserLine.Replace("hello", $"Prompt {i}"), AssistantLinkLine });
            var path = Tmp.CreateFile("focus-ring.jsonl", string.Join('\n', lines) + "\n");
            await host.LoadAsync(path);
            var navigator = Navigator(host.View);
            var list = TurnOutline(navigator);
            var latest = navigator.Latest;
            Control Focused() => (Control)host.Window.FocusManager!.GetFocusedElement()!;
            bool Ringed() => Focused().Classes.Contains(":focus-visible");
            bool InRow(ChatItemViewModel row) =>
                host.View.NavigatorTranscript.ContainerFromItem(row) is { } container && container.IsVisualAncestorOf(Focused());

            // Clicked: the pill opens the outline, an entry jumps to its turn, and the capsule jumps to the latest output.
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            PresentAndLocate(host, map);
            var pill = map.Viewport()!.Value;
            var onPill = map.TranslatePoint(new Point(map.Bounds.Width / 2, pill.Top + pill.Height / 2), host.Window)!.Value;
            host.Window.MouseDown(onPill, MouseButton.Left);
            host.Window.MouseUp(onPill, MouseButton.Left);
            host.Settle();
            await Assert.That(list.IsKeyboardFocusWithin).IsTrue();
            await Assert.That(Ringed()).IsFalse();
            var clicked = (ChatTurnOutlineEntry)list.Items[list.SelectedIndex - 1]!;
            Click(host, list.ContainerFromIndex(list.SelectedIndex - 1)!);
            await Assert.That(InRow(clicked.Destination!.Row)).IsTrue();
            await Assert.That(Ringed()).IsFalse();
            await Assert.That(latest.IsEffectivelyVisible).IsTrue();
            Click(host, latest);
            await Assert.That(latest.IsEffectivelyVisible).IsFalse();
            await Assert.That(host.View.NavigatorTranscript.IsVisualAncestorOf(Focused())).IsTrue();
            await Assert.That(Ringed()).IsFalse();

            // Keyed: the same steps from the keyboard show where focus went.
            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            await Assert.That(list.IsKeyboardFocusWithin).IsTrue();
            await Assert.That(Ringed()).IsTrue();
            host.Press(PhysicalKey.Home);
            var keyed = (ChatTurnOutlineEntry)list.SelectedItem!;
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(InRow(keyed.Destination!.Row)).IsTrue();
            await Assert.That(Ringed()).IsTrue();
            latest.Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(latest.IsEffectivelyVisible).IsFalse();
            await Assert.That(host.View.NavigatorTranscript.IsVisualAncestorOf(Focused())).IsTrue();
            await Assert.That(Ringed()).IsTrue();
        } finally {
            TurnPreview(false);
            ReducedMotion.OverrideForTesting(null);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Typing_in_the_outline_filters_the_turns_and_escape_clears_before_closing() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            ReducedMotion.OverrideForTesting(true);
            TurnPreview(true);
            var lines = Enumerable.Range(1, 40).SelectMany(i => new[] { UserLine.Replace("hello", $"Prompt {i}"), AssistantLinkLine });
            var path = Tmp.CreateFile("filter.jsonl", string.Join('\n', lines) + "\n");
            await host.LoadAsync(path);
            var navigator = Navigator(host.View);
            var list = TurnOutline(navigator);
            var filter = navigator.FindControl<TextBox>("OutlineFilter")!;
            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            await Assert.That(list.IsKeyboardFocusWithin).IsTrue();

            host.Window.KeyTextInput("Prompt 3");
            host.Settle();
            await Assert.That(filter.IsFocused).IsTrue();
            var clearFilter = navigator.FindControl<Button>("ClearFilterButton")!;
            await Assert.That(clearFilter.IsEffectivelyVisible).IsTrue();
            await Assert.That(navigator.FindControl<TextBlock>("HistoryStatus")!.Text).IsEqualTo("11 of 40");
            var shown = list.Items.OfType<ChatTurnOutlineEntry>().Select(entry => entry.Summary).ToArray();
            await Assert.That(shown).IsEquivalentTo(["Prompt 3", "Prompt 30", "Prompt 31", "Prompt 32", "Prompt 33",
                "Prompt 34", "Prompt 35", "Prompt 36", "Prompt 37", "Prompt 38", "Prompt 39"], CollectionOrdering.Matching);
            await Assert.That(((ChatTurnOutlineEntry)list.SelectedItem!).Summary).IsEqualTo("Prompt 3");
            host.Press(PhysicalKey.ArrowDown);
            await Assert.That(((ChatTurnOutlineEntry)list.SelectedItem!).Summary).IsEqualTo("Prompt 30");
            await Assert.That(filter.IsFocused).IsTrue();

            // Output arriving while the filter is in use keeps the turn selected for Enter.
            await host.AppendLinesAndTickAsync(path, UserLine.Replace("hello", "Prompt 300"));
            host.Settle();
            await Assert.That(list.Items.OfType<ChatTurnOutlineEntry>().Last().Summary).IsEqualTo("Prompt 300");
            await Assert.That(((ChatTurnOutlineEntry?)list.SelectedItem)?.Summary).IsEqualTo("Prompt 30");
            await Assert.That(filter.IsFocused).IsTrue();

            host.Press(PhysicalKey.Escape);
            await Assert.That(filter.Text).IsEqualTo("");
            await Assert.That(clearFilter.IsEffectivelyVisible).IsFalse();
            await Assert.That(list.IsEffectivelyVisible).IsTrue();
            await Assert.That(list.ItemCount).IsEqualTo(41);

            host.Window.KeyTextInput("no-such-turn");
            host.Settle();
            var emptyText = navigator.FindControl<TextBlock>("EmptyOutlineText")!;
            await Assert.That(emptyText.IsEffectivelyVisible).IsTrue();
            await Assert.That(emptyText.Text).IsEqualTo("No matching turns");
            await Assert.That(navigator.FindControl<TextBlock>("HistoryStatus")!.Text).IsEqualTo("0 matches");
            Click(host, clearFilter);
            await Assert.That(filter.Text).IsEqualTo("");
            await Assert.That(emptyText.IsEffectivelyVisible).IsFalse();
            await Assert.That(list.ItemCount).IsEqualTo(41);

            host.Window.KeyTextInput("Prompt 12");
            host.Settle();
            var target = ((ChatTurnOutlineEntry)list.SelectedItem!).Destination!.Row;
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(list.IsEffectivelyVisible).IsFalse();
            await Assert.That(host.View.NavigatorTranscript.ContainerFromItem(target)).IsNotNull();
        } finally {
            TurnPreview(false);
            ReducedMotion.OverrideForTesting(null);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_navigator_jump_without_saved_positions_does_not_hold_a_rebound_view_off_the_tail() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            ReducedMotion.OverrideForTesting(true);
            TurnPreview(true);
            var lines = Enumerable.Range(1, 40).SelectMany(i => new[] { UserLine.Replace("hello", $"Prompt {i}"), AssistantLinkLine });
            var path = Tmp.CreateFile("unsaved-hold.jsonl", string.Join('\n', lines) + "\n");
            await host.LoadAsync(path);
            OutlineToggle(Navigator(host.View)).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            host.Press(PhysicalKey.Home);
            host.Press(PhysicalKey.Enter);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsLessThan(host.Scroll.ScrollBarMaximum.Y - 2);

            host.View.DataContext = null;
            host.View.DataContext = host.Chat;
            host.Settle();
            var rowsBefore = host.Chat.Items.Count;
            await host.AppendAndTickAsync(path, 8);
            host.Settle();
            await Assert.That(host.Chat.Items.Count).IsGreaterThan(rowsBefore);
            await Assert.That(host.Scroll.Offset.Y).IsGreaterThanOrEqualTo(host.Scroll.ScrollBarMaximum.Y - 2);
        } finally {
            TurnPreview(false);
            ReducedMotion.OverrideForTesting(null);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Navigator_reveals_a_folded_prompt_and_keeps_the_bookmark_and_find_query() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            TurnPreview(true);
            var lines = Enumerable.Range(1, 20).SelectMany(i => new[] {
                UserLine.Replace("hello", $"Review patch {i}"), AssistantLinkLine,
            });
            await host.LoadAsync(Tmp.CreateFile("fold.jsonl", string.Join('\n', lines) + "\n"));
            var first = host.Chat.Items.OfType<UserTurnItem>().First();
            var second = host.Chat.Items.OfType<UserTurnItem>().Skip(1).First();
            host.Chat.Topics.ToggleChange(first);
            host.Chat.Topics.ToggleChange(host.Chat.Items.OfType<UserTurnItem>().Skip(4).First());
            var fold = host.Chat.Topics.All[0];
            await host.Chat.Bookmarks.ToggleMessageCommand.Execute(second);
            var bookmark = second.Bookmark;
            host.Chat.Find.Query = "Review patch";
            await fold.ToggleCommand.Execute();
            host.Settle();
            await Assert.That(fold.IsExpanded).IsFalse();

            var navigator = Navigator(host.View);
            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            host.Press(PhysicalKey.Home);
            host.Press(PhysicalKey.ArrowDown);
            var list = TurnOutline(navigator);
            await Assert.That(((ChatTurnOutlineEntry)list.SelectedItem!).Detail).Contains("Folded topic");
            var peer = ControlAutomationPeer.CreatePeerForElement(list.ContainerFromIndex(list.SelectedIndex)!);
            peer.GetProvider<IInvokeProvider>()!.Invoke();
            host.Settle();
            await Assert.That(fold.IsExpanded).IsTrue();
            await Assert.That(second.Bookmark).IsSameReferenceAs(bookmark);
            await Assert.That(host.Chat.Find.Query).IsEqualTo("Review patch");
            await Assert.That(host.View.FindControl<ItemsControl>("ChatItems")!.ContainerFromItem(second)).IsNotNull();
        } finally {
            TurnPreview(false);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Expanding_a_folded_topic_at_the_end_lists_each_of_its_turns_once() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            TurnPreview(true);
            var lines = Enumerable.Range(1, 8).SelectMany(i => new[] { UserLine.Replace("hello", $"Step {i}"), AssistantLinkLine });
            await host.LoadAsync(Tmp.CreateFile("last-fold.jsonl", string.Join('\n', lines) + "\n"));
            host.Chat.Topics.ToggleChange(host.Chat.Items.OfType<UserTurnItem>().Skip(5).First());
            var fold = host.Chat.Topics.All.Single();
            await fold.ToggleCommand.Execute();
            host.Settle();
            await Assert.That(host.Chat.Items[^1]).IsSameReferenceAs(fold);

            await fold.ToggleCommand.Execute();
            host.Settle();
            var navigator = Navigator(host.View);
            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            host.Press(PhysicalKey.Enter);
            var numbers = TurnOutline(navigator).Items.OfType<ChatTurnOutlineEntry>()
                .Select(entry => entry.Number).Where(number => number.Length > 0).ToList();
            await Assert.That(numbers).IsEquivalentTo(Enumerable.Range(1, 8).Select(i => i.ToString(CultureInfo.CurrentCulture)), CollectionOrdering.Matching);
        } finally {
            TurnPreview(false);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Navigator_remote_partial_turn_loads_history_and_tracks_access_without_new_rows() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 350).Select(i => i % 30 == 0
            ? RemoteFixtures.Event(i, CanonicalEventTypes.UserMessageReceived, $$"""{"content":"Prompt {{i}}"}""")
            : RemoteFixtures.Event(i, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"Reply {{i}}"}"""))]);
        var chat = new ChatTabViewModel("remote", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(),
            key => new RemoteTranscriptFeed(key, "gemini", access, server.Reader, lane, time, _ => { }) { ReadsAheadWithin = 0 },
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        window.Show();
        try {
            await WaitUntilAsync(() => chat.Items.Count == 300, what: "the loaded tail");
            var baseline = server.RequestCount;
            TurnPreview(true);
            await WaitUntilAsync(() => view.GetVisualDescendants().OfType<ChatTurnNavigator>().Any(n => n.IsVisible), what: "the remote turn navigator");
            // The poll resumes above Render priority, so the navigator's first layout pass, which puts the toggle
            // in the tree where it can take focus, may still be queued.
            window.UpdateLayout();
            var navigator = Navigator(view);
            await Assert.That(OutlineToggle(navigator).Focus(NavigationMethod.Tab)).IsTrue();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            var list = TurnOutline(navigator);
            await Assert.That(server.RequestCount).IsEqualTo(baseline);
            var loadEarlier = navigator.FindControl<Button>("LoadEarlierButton")!;
            await Assert.That(list.Items.OfType<ChatTurnOutlineEntry>().First().Summary).IsEqualTo("Prompt 60");
            await Assert.That(list.Items.OfType<ChatTurnOutlineEntry>().All(entry => !entry.Destination.Partial)).IsTrue();
            await Assert.That(navigator.FindControl<TextBlock>("HistoryStatus")!.Text).IsEqualTo("Latest 10 turns");
            await Assert.That(loadEarlier.IsEffectivelyVisible).IsTrue();
            window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            await Assert.That(loadEarlier.IsFocused).IsTrue();
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            await Assert.That(list.IsKeyboardFocusWithin).IsTrue();
            await Assert.That(list.SelectedIndex).IsEqualTo(0);
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            await Assert.That(loadEarlier.IsFocused).IsTrue();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await WaitUntilAsync(() => chat.Items.Count == 350 && !loadEarlier.IsEffectivelyVisible,
                what: "the manually requested page and the outline update");
            await Assert.That(server.RequestCount).IsEqualTo(baseline + 1);
            await Assert.That(list.IsEffectivelyVisible).IsTrue();

            access.OnNext(SessionAccessState.Denied);
            await WaitUntilAsync(() => !navigator.IsVisible, what: "the inaccessible outline to disappear");
            await Assert.That(list.ItemCount).IsEqualTo(0);

            var last = chat.Items[^1];
            access.OnNext(SessionAccessState.Established);
            await WaitUntilAsync(() => navigator.IsVisible, what: "the restored outline without new events");
            await Assert.That(chat.Items.Count).IsEqualTo(350);
            await Assert.That(chat.Items[^1]).IsSameReferenceAs(last);
            OutlineToggle(navigator).Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            await Assert.That(list.IsEffectivelyVisible).IsTrue();
            await Assert.That(list.Items.OfType<ChatTurnOutlineEntry>().Select(entry => entry.Summary)).Contains("Prompt 330");
        } finally {
            TurnPreview(false);
            window.Close();
            await chat.TeardownAsync();
        }
    });

    /// A long session's first paint reads only its tail, and the map's stretch for the rest says so. Dragging
    /// the pill to the top lands in the space held for that history: a loading band stands there while large
    /// pages arrive, and the session's first prompt ends up at the top.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Dragging_the_navigator_to_the_top_pages_back_to_the_first_event_behind_a_loading_band() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 2500).Select(i => i % 30 == 0
            ? RemoteFixtures.Event(i, CanonicalEventTypes.UserMessageReceived, $$"""{"content":"Prompt {{i}}"}""")
            : RemoteFixtures.Event(i, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"Reply {{i}}"}"""))]);
        var chat = new ChatTabViewModel("remote", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(),
            key => new RemoteTranscriptFeed(key, "gemini", access, server.Reader, lane, time, _ => { }),
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        var list = view.FindControl<ItemsControl>("ChatItems")!;
        ScrollViewer Scroll() => view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ChatScroll");
        bool BandShown() => list.GetVisualDescendants().OfType<TextBlock>().Any(text => text is { Text: "Loading earlier messages…", IsEffectivelyVisible: true }
            && text.TranslatePoint(default, Scroll()) is { } at && at.Y < Scroll().Viewport.Height && at.Y + text.Bounds.Height > 0);
        void Frames(int count) {
            for (var frame = 0; frame < count; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }
        window.Show();
        try {
            await WaitUntilAsync(() => chat.Items.Count == RemoteTranscriptFeed.Window, what: "the loaded tail");
            Frames(20);
            await Assert.That(server.Requests.Count).IsEqualTo(1);
            await Assert.That(BandShown()).IsFalse();
            TurnPreview(true);
            await WaitUntilAsync(() => view.GetVisualDescendants().OfType<ChatTurnNavigator>().Any(n => n.IsVisible), what: "the remote turn navigator");
            var navigator = Navigator(view);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            window.UpdateLayout();
            window.MouseMove(map.TranslatePoint(new Point(map.Bounds.Width / 2, map.Bounds.Height * 0.2), window)!.Value);
            Frames(2);
            await Assert.That(navigator.FindControl<Border>("TurnPeek")!.IsEffectivelyVisible).IsTrue();
            await Assert.That(navigator.FindControl<TextBlock>("PeekTitle")!.Text).IsEqualTo("Earlier turns");
            await Assert.That(server.Requests.Count).IsEqualTo(1);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Gate = () => release.Task;
            var pill = map.Viewport()!.Value;
            var from = map.TranslatePoint(new Point(map.Bounds.Width / 2, pill.Top + pill.Height / 2), window)!.Value;
            var top = map.TranslatePoint(new Point(map.Bounds.Width / 2, 0), window)!.Value;
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            for (var step = 1; step <= 10; step++) {
                window.MouseMove(new Point(from.X, from.Y + (top.Y - from.Y) * step / 10), RawInputModifiers.LeftMouseButton);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            window.MouseUp(new Point(top.X, top.Y), MouseButton.Left);
            Frames(5);
            await Assert.That(Scroll().Offset.Y).IsLessThan(1);
            await Assert.That(BandShown()).IsTrue();

            release.SetResult();
            await WaitUntilAsync(() => {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                return chat.Items.Count > 0 && chat.Items[0] is UserTurnItem { Text: "Prompt 0" };
            }, what: "the session's first prompt");
            Frames(10);
            // Far above the loaded rows, each page is the server's largest: 2,200 events in three reads.
            await Assert.That(server.Requests.Count).IsEqualTo(4);
            await Assert.That(BandShown()).IsFalse();
            var first = list.ContainerFromIndex(0)?.TranslatePoint(default, Scroll())?.Y;
            await Assert.That(first).IsNotNull();
            await Assert.That(first!.Value).IsBetween(0, Scroll().Viewport.Height / 2);
        } finally {
            TurnPreview(false);
            window.Close();
            await chat.TeardownAsync();
        }
    });

    /// While the map holds its geometry, a place in the space held for history not loaded yet stays put
    /// however the first loaded row measures since.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_held_map_keeps_places_above_the_first_row_as_that_row_measures() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var paragraph = string.Join(' ', Enumerable.Repeat("a reply long enough to wrap", 40));
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 2500).Select(i =>
            RemoteFixtures.Event(i, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"{{(i == 2200 ? paragraph : $"Reply {i}")}}"}"""))]);
        var chat = new ChatTabViewModel("remote", AgentOrigin.Remote,
            Observable.Return(new ChatSessionInfo("Ended", "Ended", "gemini", null, null, null, true, "", "s1")), Observable.Return<string[]?>(null),
            new ViewModels.AcceptingChatPromptInput(), new NoAttachmentUploader(),
            key => new RemoteTranscriptFeed(key, "gemini", access, server.Reader, new FakeServerLane(), time, _ => { }),
            new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));
        var view = new ChatTabView { DataContext = chat };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        var list = view.FindControl<ItemsControl>("ChatItems")!;
        ScrollViewer Scroll() => view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "ChatScroll");
        ChatVirtualizingPanel Panel() => (ChatVirtualizingPanel)list.ItemsPanelRoot!;
        void Settle() {
            for (var frame = 0; frame < 5; frame++) {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }
        window.Show();
        try {
            TurnPreview(true);
            await WaitUntilAsync(() => chat.Items.Count == RemoteTranscriptFeed.Window, what: "the loaded tail");
            Settle();
            var map = Navigator(view).FindControl<ChatTurnMap>("TurnMap")!;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Gate = () => release.Task;
            map.Frozen = true;
            var heldFirst = Panel().ProjectedRowStart(1) - Panel().ProjectedRowStart(0);
            window.MouseWheel(list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2), window)!.Value, new Vector(0, 1));
            Settle();
            Scroll().Offset = new Vector(0, Panel().TranslatePoint(new Point(0, Panel().Reserve), Scroll())!.Value.Y + Scroll().Offset.Y);
            Settle();
            window.Width = 500;
            Settle();
            await Assert.That(Math.Abs(Panel().ProjectedRowStart(1) - Panel().ProjectedRowStart(0) - heldFirst)).IsGreaterThan(1);

            var inset = Panel().TranslatePoint(default, Scroll())!.Value.Y + Scroll().Offset.Y;
            var place = inset + Panel().Reserve / 2;
            await Assert.That(map.Translate(place, toHeld: false)).IsEqualTo(place).Within(0.5);
            await Assert.That(map.Translate(place, toHeld: true)).IsEqualTo(place).Within(0.5);
            release.SetResult();
        } finally {
            TurnPreview(false);
            window.Close();
            await chat.TeardownAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_press_on_a_mark_jumps_even_when_the_pill_scrolls_under_it_before_release() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            ReducedMotion.OverrideForTesting(true);
            TurnPreview(true);
            var lines = Enumerable.Range(1, 40).SelectMany(i => new[] { UserLine.Replace("hello", $"Prompt {i}"), AssistantLinkLine });
            await host.LoadAsync(Tmp.CreateFile("pill-moves.jsonl", string.Join('\n', lines) + "\n"));
            var navigator = Navigator(host.View);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            var outline = TurnOutline(navigator);
            WheelUp(host);
            host.Settle();
            var y = Enumerable.Range(0, (int)map.Bounds.Height).Select(at => at + 0.5)
                .Last(at => map.DestinationAt(new Point(1, at)) >= 0 && !map.OnPill(new Point(1, at)));
            var target = map.Index!.Starts[map.DestinationAt(new Point(1, y))].Row;
            var mark = map.TranslatePoint(new Point(map.Bounds.Width / 2, y), host.Window)!.Value;
            host.Window.MouseMove(mark);
            host.Window.MouseDown(mark, MouseButton.Left);
            // Scrolling that carries on during the press brings the pill under the pointer.
            host.Scroll.Offset = host.Scroll.Offset.WithY(map.OffsetAt(y - map.Viewport()!.Value.Height / 2));
            host.Settle();
            await Assert.That(map.OnPill(new Point(1, y))).IsTrue();

            host.Window.MouseUp(mark, MouseButton.Left);
            host.Settle();
            await Assert.That(outline.IsEffectivelyVisible).IsFalse();
            await Assert.That(host.View.NavigatorTranscript.ContainerFromItem(target)).IsNotNull();
        } finally {
            TurnPreview(false);
            ReducedMotion.OverrideForTesting(null);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Output_arriving_during_a_drag_shows_no_preview() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            TurnPreview(true);
            var lines = Enumerable.Range(1, 40).SelectMany(i => new[] { UserLine.Replace("hello", $"Prompt {i}"), AssistantLinkLine });
            var path = Tmp.CreateFile("drag-refresh.jsonl", string.Join('\n', lines) + "\n");
            await host.LoadAsync(path);
            var navigator = Navigator(host.View);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            var peek = navigator.FindControl<Border>("TurnPeek")!;
            var y = Enumerable.Range(0, (int)map.Bounds.Height).Select(at => at + 0.5)
                .First(at => map.DestinationAt(new Point(1, at)) >= 0 && !map.OnPill(new Point(1, at)));
            var mark = map.TranslatePoint(new Point(map.Bounds.Width / 2, y), host.Window)!.Value;
            host.Window.MouseMove(mark);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsTrue();

            host.Window.MouseDown(mark, MouseButton.Left);
            host.Window.MouseMove(mark.WithY(mark.Y + 30), RawInputModifiers.LeftMouseButton);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();
            await host.AppendLinesAndTickAsync(path, UserLine.Replace("hello", "Arrives mid-drag"), AssistantLinkLine);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();
            host.Window.MouseUp(mark.WithY(mark.Y + 30), MouseButton.Left);
        } finally {
            TurnPreview(false);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_composer_holds_still_under_the_transcript_column_when_the_navigator_appears() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            // Wide enough that the column is its reading measure rather than the pane less its gutters.
            host.Window.Width = 1400;
            host.Settle();
            var find = host.View.FindControl<Control>("FindBar")!;
            var jump = host.View.FindControl<Button>("JumpToLatest")!;
            var floatingWithout = (find.Margin, jump.Margin);
            TurnPreview(true);
            var path = Tmp.CreateFile("first-turns.jsonl", "");
            await host.LoadAsync(path);
            host.Settle();
            var navigator = Navigator(host.View);
            await Assert.That(navigator.IsVisible).IsFalse();
            var composer = host.View.FindControl<Grid>("ComposerColumn")!;
            Rect Placed(Control control) => new(control.TranslatePoint(default, host.Window)!.Value, control.Bounds.Size);
            var before = Placed(composer);
            var columnBefore = host.View.FindControl<Grid>("ComposerColumn")!.Bounds.Width;

            await host.AppendLinesAndTickAsync(path, UserLine.Replace("hello", "First"), AssistantLinkLine,
                UserLine.Replace("hello", "Second"), AssistantLinkLine);
            host.Settle();
            await Assert.That(navigator.IsVisible).IsTrue();
            await Assert.That(Placed(composer)).IsEqualTo(before);
            await Assert.That(composer.Bounds.Width).IsEqualTo(columnBefore);
            // The composer is centred under the transcript column, which the navigator's gutter narrows.
            var items = Placed(host.View.FindControl<ItemsControl>("ChatItems")!);
            await Assert.That(Placed(composer).Center.X).IsEqualTo(items.Center.X).Within(1);

            // Turned off, the navigator gives the pane back to the transcript, the composer and the floating controls.
            TurnPreview(false);
            host.Settle();
            var pane = Placed(host.View.FindControl<ItemsControl>("ChatItems")!);
            await Assert.That(Placed(composer).Center.X).IsEqualTo(pane.Center.X).Within(1);
            await Assert.That((find.Margin, jump.Margin)).IsEqualTo(floatingWithout);
        } finally {
            TurnPreview(false);
            await host.CloseAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Navigator_without_multiple_turns_scrolls_as_a_thumb_until_a_second_turn_arrives() => RunOnUiAsync(async () => {
        var host = new Host(marks: false);
        try {
            TurnPreview(true);
            var paragraph = string.Join("\\n\\n", Enumerable.Repeat(
                "Streaming output without a prompt still needs a working scrollbar while the native bar is hidden.", 32));
            var tall = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + paragraph + "\"}]}}";
            var path = Tmp.CreateFile("single.jsonl", tall + "\n");
            await host.LoadAsync(path);
            host.Settle();

            var navigator = Navigator(host.View);
            var map = navigator.FindControl<ChatTurnMap>("TurnMap")!;
            var peek = navigator.FindControl<Border>("TurnPeek")!;
            var bar = host.Scroll.GetTemplateDescendants().OfType<ScrollBar>().Single(x => x.Orientation == Orientation.Vertical);
            await Assert.That(navigator.IsVisible).IsTrue();
            await Assert.That(bar.IsEffectivelyVisible).IsFalse();
            await Assert.That(map.Scrolls).IsTrue();

            using (var frame = new DrawingGroup().Open()) map.Render(frame);
            await Assert.That(map.MarkYs.Count).IsEqualTo(0);

            var mapOrigin = PresentAndLocate(host, map) - new Vector(0, map.Bounds.Height / 2);
            var upperTrack = mapOrigin + new Vector(0, 18);
            host.Window.MouseMove(upperTrack);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();

            // Clicking the track when there are no turn marks repositions the viewport instead of jumping to row 0.
            var tailOffset = host.Scroll.Offset.Y;
            await Assert.That(tailOffset).IsGreaterThan(40);
            host.Window.MouseDown(upperTrack, MouseButton.Left);
            host.Window.MouseUp(upperTrack, MouseButton.Left);
            host.Settle();
            await Assert.That(host.Scroll.Offset.Y).IsLessThan(tailOffset - 20);

            host.View.OpenTurnOutline();
            host.Settle();
            await Assert.That(navigator.FindControl<TextBlock>("HistoryStatus")!.Text).IsEqualTo("No prompts yet");
            host.Press(PhysicalKey.Escape);

            await host.AppendLinesAndTickAsync(path,
                UserLine.Replace("hello", "Follow-up prompt"), AssistantLinkLine);
            host.Settle();
            using (var frame = new DrawingGroup().Open()) map.Render(frame);
            await Assert.That(map.HasMarks).IsTrue();
            await Assert.That(map.MarkYs.Count).IsGreaterThanOrEqualTo(1);

            var bottomProbe = mapOrigin + new Vector(0, map.MarkYs[^1]);
            host.Window.MouseMove(bottomProbe);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsTrue();
            await Assert.That(navigator.FindControl<TextBlock>("PeekTitle")!.Text).IsEqualTo("Turn 1");

            // Bare track between marks previews nothing, and a click there centres the pill on the click.
            var marks = map.MarkYs.ToArray();
            var pillNow = map.Viewport()!.Value;
            var bare = Enumerable.Range(0, (int)map.Bounds.Height).Select(y => y + 0.5)
                .Where(y => marks.All(mark => Math.Abs(mark - y) > 12) && (y < pillNow.Top - 12 || y > pillNow.Top + pillNow.Height + 12))
                .OrderBy(y => Math.Abs(y - map.Bounds.Height / 2)).First();
            var track = mapOrigin + new Vector(0, bare);
            host.Window.MouseMove(track);
            host.Settle();
            await Assert.That(peek.IsEffectivelyVisible).IsFalse();
            host.Window.MouseDown(track, MouseButton.Left);
            host.Window.MouseUp(track, MouseButton.Left);
            host.Settle();
            var centredPill = map.Viewport()!.Value;
            await Assert.That(centredPill.Top + centredPill.Height / 2).IsEqualTo(bare).Within(2);
        } finally {
            TurnPreview(false);
            await host.CloseAsync();
        }
    });
}
