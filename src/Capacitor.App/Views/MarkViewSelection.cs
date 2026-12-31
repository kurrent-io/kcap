using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Capacitor.App.Services;
using MarkView.Avalonia;

namespace Capacitor.App.Views;

/// Selection behaviour MarkView lacks, built on its private selection layer: a double click
/// selects the line under the pointer, a drag can start or go on outside the viewer, and an item
/// copied from its first character keeps its list marker.
/// Every member named below is MarkView's private surface; `MarkViewSelectionTests` fails on a
/// release that renames one.
static class MarkViewSelection {
    const string LayerType = "MarkView.Avalonia.Rendering.DocumentSelectionLayer, MarkView.Avalonia";
    const string EntryType = "MarkView.Avalonia.Rendering.IndexEntry, MarkView.Avalonia";

    // An accessor cannot name a field whose type is inaccessible, so these two are read by reflection.
    static readonly FieldInfo LayerField = Private(typeof(MarkdownViewer), "_selectionLayer");
    static readonly FieldInfo EntriesField = Private(LayerField.FieldType, "_entries");

    /// The copy shortcut runs the host's own copy, which knows whether the viewer is what it shows.
    public static void Attach(Control host, MarkdownViewer viewer, Func<Task> copy) {
        host.AddHandler(InputElement.PointerPressedEvent, (_, e) => OnPressed(viewer, e), RoutingStrategies.Bubble, handledEventsToo: true);
        host.AddHandler(InputElement.KeyDownEvent, (_, e) => OnKeyDown(copy, e), RoutingStrategies.Tunnel);
    }

    /// Continues a drag at a point in the viewer's coordinates. Used when the chat scrolls under a
    /// pointer that is sitting on the viewport edge, so the selection grows without a new move.
    public static void Extend(MarkdownViewer viewer, Point pointInViewer) {
        if (LayerOf(viewer) is not { } layer) return;
        if (Anchor(layer) is null) return;
        IsDragging(viewer) = true;
        var point = viewer.TranslatePoint(pointInViewer, layer) ?? pointInViewer;
        MoveFocus(layer, point);
    }

    /// The entry's text from <paramref name="from"/> up to <paramref name="to"/>, each embedded control
    /// read as what it copies as.
    static string Readable(object entry, int from, int to) {
        var plain = PlainText(entry);
        if (EmbeddedText(entry) is not { } embedded) return plain[from..to];
        var readable = new StringBuilder();
        for (var i = from; i < to; i++) {
            if (embedded.TryGetValue(i, out var copied)) readable.Append(copied);
            else readable.Append(plain[i]);
        }
        return readable.ToString();
    }

    public static bool IsSelecting(MarkdownViewer viewer) =>
        IsDragging(viewer) && LayerOf(viewer) is { } layer && Anchor(layer) is not null;

    /// MarkView's own text, except that a selection from an item's first character takes the item's
    /// marker too: the marker is an entry of its own that a drag over the item's text never reaches.
    public static string SelectedText(MarkdownViewer viewer) {
        if (LayerOf(viewer) is not { } layer || Anchor(layer) is not { } anchor || Focus(layer) is not { } focus || anchor == focus) return "";
        var from = Math.Min(anchor, focus);
        object? marker = null;
        foreach (var entry in Entries(layer)) {
            var start = AbsStart(entry);
            if (start > from) break;
            if (start == from && marker is not null) return PlainText(marker) + Separator(marker) + viewer.GetSelectedText();
            marker = IsMarker(entry) ? entry : null;
        }
        return viewer.GetSelectedText();
    }

    /// Selects the first run of text that reads as <paramref name="quote"/>, whitespace aside, and
    /// returns where it starts in the viewer's coordinates; null when the viewer shows no such text.
    public static Rect? Select(MarkdownViewer viewer, string quote) {
        if (LayerOf(viewer) is not { } layer) return null;
        var needle = string.Join(' ', quote.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (needle.Length == 0) return null;
        // Each character kept, with the offset it starts at and the entry it is laid out in.
        var text = new StringBuilder();
        var at = new List<(int Offset, object Entry, int Index)>();
        void Keep(char c, int offset, object entry, int index) {
            if (char.IsWhiteSpace(c)) {
                if (text.Length == 0 || text[^1] == ' ') return;
                c = ' ';
            }
            text.Append(c);
            at.Add((offset, entry, index));
        }
        foreach (var entry in Entries(layer)) {
            var start = AbsStart(entry);
            var length = PlainText(entry).Length;
            for (var i = 0; i < length; i++)
                foreach (var c in Readable(entry, i, i + 1)) Keep(c, start + i, entry, i);
            foreach (var c in Separator(entry)) Keep(c, start + length, entry, length);
        }
        var found = text.ToString().IndexOf(needle, StringComparison.Ordinal);
        if (found < 0) return null;
        var (first, last) = (at[found], at[found + needle.Length - 1]);
        Anchor(layer) = first.Offset;
        Focus(layer) = last.Offset + 1;
        Changed(layer);
        layer.InvalidateVisual();
        if (TextBlockOf(first.Entry) is not { } block) return null;
        if (block.TranslatePoint(new Point(block.Padding.Left, block.Padding.Top), viewer) is not { } origin) return null;
        return block.TextLayout.HitTestTextPosition(first.Index).Translate(origin);
    }

    /// The text of the block under a point in the viewer's coordinates, or the nearest one, without a
    /// list item's marker, and how many blocks before it read the same, whitespace aside.
    public static (string Text, int Occurrence)? BlockAt(MarkdownViewer viewer, Point pointInViewer) {
        if (LayerOf(viewer) is not { } layer) return null;
        var point = viewer.TranslatePoint(pointInViewer, layer) ?? pointInViewer;
        var entry = HitTestEntry(layer, point) is { } hit && !IsMarker(hit) ? hit
            : Nearest(layer, point) is { } inside ? HitTestEntry(layer, inside) : null;
        if (entry is null) return null;
        var text = Whole(entry);
        var words = Words(text);
        var occurrence = 0;
        foreach (var earlier in Entries(layer)) {
            if (ReferenceEquals(earlier, entry)) break;
            if (!IsMarker(earlier) && Words(Whole(earlier)) == words) occurrence++;
        }
        return (text, occurrence);
    }

    /// Each block's laid-out text behind its list marker, with what each embedded control in it copies as,
    /// by its offset in that text.
    internal static IEnumerable<(TextBlock Block, string Text, int Marker, IReadOnlyDictionary<int, string> Embedded)> SelectionBlocks(
            MarkdownViewer viewer) {
        if (LayerOf(viewer) is not { } layer) yield break;
        var marker = "";
        foreach (var entry in Entries(layer)) {
            if (IsMarker(entry)) {
                marker = PlainText(entry) + Separator(entry);
                continue;
            }
            if (TextBlockOf(entry) is { } block) {
                var shift = marker.Length;
                yield return (block, marker + PlainText(entry), shift,
                    EmbeddedText(entry)?.ToDictionary(e => e.Key + shift, e => e.Value) ?? []);
            }
            marker = "";
        }
    }

    static string Whole(object entry) => Readable(entry, 0, PlainText(entry).Length);

    static string Words(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static async Task CopyAsync(MarkdownViewer viewer, Func<bool> allowed) {
        var text = SelectedText(viewer);
        if (text.Length == 0 || TopLevel.GetTopLevel(viewer)?.Clipboard is not { } clipboard) return;
        await MarkdownClipboard.InOrder(() => allowed() ? clipboard.SetTextAsync(text.ReplaceLineEndings()) : Task.CompletedTask);
    }

    static void OnPressed(MarkdownViewer viewer, PointerPressedEventArgs e) {
        if (!e.GetCurrentPoint(viewer).Properties.IsLeftButtonPressed) return;
        if (LayerOf(viewer) is not { } layer) return;
        var point = e.GetPosition(layer);
        // MarkView selects a word on a second click and a line on a third.
        if (e.ClickCount == 2 && HitTestOffset(layer, point) is not null) Press(layer, point, clickCount: 3);
    }

    /// A drag that starts left of a line, outside the viewer's own bounds, where MarkView hears no press.
    public static bool TryStartFromLeft(MarkdownViewer viewer, PointerPressedEventArgs e) {
        if (e.ClickCount != 1 || !e.GetCurrentPoint(viewer).Properties.IsLeftButtonPressed || PressedOnControl(e)) return false;
        if (LayerOf(viewer) is not { } layer) return false;
        var point = e.GetPosition(layer);
        if (HitTestOffset(layer, point) is not null) return false;
        if (LeftPadding(layer, point) is not { } inside || HitTestOffset(layer, inside) is null) return false;
        Press(layer, inside, clickCount: 1);
        IsDragging(viewer) = true;
        viewer.Focus();
        // MarkView's content grid owns its move/release handlers, including capture release.
        e.Pointer.Capture(viewer.Content as IInputElement);
        layer.InvalidateVisual();
        e.Handled = true;
        return true;
    }

    static bool PressedOnControl(PointerPressedEventArgs e) {
        for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent())
            if (visual is Button or TextBox or Avalonia.Controls.Primitives.ScrollBar or MarkdownImage { Target: not null } or GitHubLinkChip) return true;
        return false;
    }

    static Point? LeftPadding(Visual layer, Point point) {
        foreach (var entry in Entries(layer)) {
            if (IsMarker(entry) || TextBlockOf(entry) is not { } block || block.TranslatePoint(default, layer) is not { } origin) continue;
            var local = point - origin;
            if (local.X >= block.Padding.Left) continue;
            var y = block.Padding.Top;
            foreach (var line in block.TextLayout.TextLines) {
                if (local.Y >= y && local.Y < y + line.Height)
                    return new Point(origin.X + block.Padding.Left, point.Y);
                y += line.Height;
            }
        }
        return null;
    }

    static void OnKeyDown(Func<Task> copy, KeyEventArgs e) {
        var hotkeys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
        if (hotkeys is null || !hotkeys.Copy.Any(g => g.Matches(e))) return;
        _ = copy();
        e.Handled = true;
    }

    /// The point inside the nearest block, pulled in from whichever side the pointer left by.
    static Point? Nearest(Visual layer, Point point) {
        Point? best = null;
        var bestDistance = double.MaxValue;
        foreach (var entry in Entries(layer)) {
            if (IsMarker(entry) || TextBlockOf(entry) is not { } block || block.TranslatePoint(default, layer) is not { } origin) continue;
            var bounds = new Rect(origin, block.Bounds.Size);
            var inside = new Point(Math.Clamp(point.X, bounds.Left, bounds.Right), Math.Clamp(point.Y, bounds.Top, bounds.Bottom));
            var gap = point - inside;
            var distance = gap.X * gap.X + gap.Y * gap.Y;
            if (distance < bestDistance) (best, bestDistance) = (inside, distance);
        }
        return best;
    }

    static FieldInfo Private(Type type, string name) =>
        type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.FullName, name);

    static Visual? LayerOf(MarkdownViewer viewer) => (Visual?)LayerField.GetValue(viewer);

    static IList Entries(object layer) => (IList)EntriesField.GetValue(layer)!;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_isDragging")]
    static extern ref bool IsDragging(MarkdownViewer viewer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_anchor")]
    static extern ref int? Anchor([UnsafeAccessorType(LayerType)] object layer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_focus")]
    static extern ref int? Focus([UnsafeAccessorType(LayerType)] object layer);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HitTestOffset")]
    static extern int? HitTestOffset([UnsafeAccessorType(LayerType)] object layer, Point point);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HitTestEntry")]
    [return: UnsafeAccessorType(EntryType)]
    static extern object? HitTestEntry([UnsafeAccessorType(LayerType)] object layer, Point point);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnPointerMoved")]
    static extern void MoveFocus([UnsafeAccessorType(LayerType)] object layer, Point point);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnPointerPressed")]
    static extern void Press([UnsafeAccessorType(LayerType)] object layer, Point point, int clickCount);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReportSelectionChange")]
    static extern void Changed([UnsafeAccessorType(LayerType)] object layer);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_TextBlock")]
    static extern TextBlock? TextBlockOf([UnsafeAccessorType(EntryType)] object entry);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsMarker")]
    static extern bool IsMarker([UnsafeAccessorType(EntryType)] object entry);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_PlainText")]
    static extern string PlainText([UnsafeAccessorType(EntryType)] object entry);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_EmbeddedText")]
    static extern IReadOnlyDictionary<int, string>? EmbeddedText([UnsafeAccessorType(EntryType)] object entry);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Separator")]
    static extern string Separator([UnsafeAccessorType(EntryType)] object entry);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_AbsStart")]
    static extern int AbsStart([UnsafeAccessorType(EntryType)] object entry);
}
