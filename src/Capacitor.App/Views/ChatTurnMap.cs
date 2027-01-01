using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// Marks where turns start along the loaded transcript, over a quiet track and a filled viewport pill. The
/// stretch standing for history not loaded yet is dotted.
internal sealed class ChatTurnMap : Control {
    internal const int MaxBuckets = 96;
    internal const double Inset = 5;
    // The pill's rounded ends reach past the stretch of transcript it stands for, so the turn at the top of the
    // view sits on its straight part rather than in a cap.
    const double CapRoom = 9;
    const double Edge = Inset + CapRoom;
    const double RimGap = 1.5;

    double ScaleHeight => Bounds.Height - 2 * Edge;

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<ChatTurnMap, IBrush?>(nameof(TrackBrush));
    public static readonly StyledProperty<IBrush?> MarkBrushProperty =
        AvaloniaProperty.Register<ChatTurnMap, IBrush?>(nameof(MarkBrush));
    public static readonly StyledProperty<IBrush?> ViewportFillBrushProperty =
        AvaloniaProperty.Register<ChatTurnMap, IBrush?>(nameof(ViewportFillBrush));
    public static readonly StyledProperty<IBrush?> ViewportBrushProperty =
        AvaloniaProperty.Register<ChatTurnMap, IBrush?>(nameof(ViewportBrush));
    public static readonly StyledProperty<IBrush?> ActiveMarkBrushProperty =
        AvaloniaProperty.Register<ChatTurnMap, IBrush?>(nameof(ActiveMarkBrush));

    public IBrush? TrackBrush {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? MarkBrush {
        get => GetValue(MarkBrushProperty);
        set => SetValue(MarkBrushProperty, value);
    }

    public IBrush? ViewportFillBrush {
        get => GetValue(ViewportFillBrushProperty);
        set => SetValue(ViewportFillBrushProperty, value);
    }

    public IBrush? ViewportBrush {
        get => GetValue(ViewportBrushProperty);
        set => SetValue(ViewportBrushProperty, value);
    }

    public IBrush? ActiveMarkBrush {
        get => GetValue(ActiveMarkBrushProperty);
        set => SetValue(ActiveMarkBrushProperty, value);
    }

    internal ChatTurnIndex? Index { get; set; }
    internal ScrollViewer? Scroll { get; set; }
    internal ChatVirtualizingPanel? Panel { get; set; }
    internal bool IsWide { get; set; }
    internal int Hovered { get; set; } = -1;
    internal bool HasMarks => Index?.Starts.Count > 1;
    internal bool Scrolls => Scroll is { } scroll && scroll.Extent.Height > scroll.Viewport.Height + 0.5;
    /// Where the marks were painted, and the hovered one, in the last render.
    internal IReadOnlyList<double> MarkYs => _markYs;
    internal double? HighlightedY { get; private set; }
    readonly List<double> _markYs = [];
    double[]? _frozen;
    double _frozenExtent;

    /// Holds the row geometry the map was drawn with while the reader uses it. Rows measured by a jump or a
    /// scroll then leave the marks under the pointer where they are; the viewport pill follows the reader
    /// through the held rows. Appended rows refresh the held geometry.
    internal bool Frozen {
        get => _frozen is not null;
        set {
            if (value == (_frozen is not null)) return;
            _frozen = null;
            if (value) Hold();
            InvalidateVisual();
        }
    }

    void Hold() {
        if (Panel is not { } panel || Scroll is not { } scroll) return;
        _frozen = panel.CopyRowStarts();
        _frozenExtent = scroll.Extent.Height;
    }

    // Only a change in the rows themselves replaces the held geometry, never a row measuring differently.
    double[]? Held() {
        if (_frozen is { } frozen && Panel is { } panel && frozen.Length != panel.RowStartCount) Hold();
        return _frozen;
    }

    double Extent => Held() is not null ? _frozenExtent : Scroll?.Extent.Height ?? 0;
    double RowStart(ChatVirtualizingPanel panel, int index) =>
        Held() is { } frozen ? frozen[Math.Clamp(index, 0, frozen.Length - 1)] : panel.ProjectedRowStart(index);

    int RowAt(ChatVirtualizingPanel panel, double y) {
        if (Held() is not { } frozen) return panel.ProjectedRowAt(y);
        var index = Array.BinarySearch(frozen, y);
        return Math.Clamp(index >= 0 ? index : ~index - 1, 0, Math.Max(0, frozen.Length - 2));
    }

    // Moves a content offset between the live rows and the held ones, keeping its row and its place within it.
    internal double Translate(double offset, bool toHeld) {
        if (Held() is not { } frozen || Panel is not { } panel || Scroll is not { } scroll
            || panel.TranslatePoint(default, scroll) is not { } origin) return offset;
        var inset = origin.Y + scroll.Offset.Y;
        var y = offset - inset;
        if (y <= 0) return offset;
        double From(int i) => toHeld ? panel.ProjectedRowStart(i) : frozen[i];
        double To(int i) => toHeld ? frozen[i] : panel.ProjectedRowStart(i);
        var last = frozen.Length - 1;
        if (y >= From(last)) return inset + To(last) + (y - From(last));
        // Above the first row lies only the space held for history not loaded yet, which no row measures.
        if (y < From(0)) return inset + To(0) + (y - From(0));
        var row = toHeld ? panel.ProjectedRowAt(y) : RowAt(panel, y);
        var span = From(row + 1) - From(row);
        var within = span > 0 ? (y - From(row)) / span : 0;
        return inset + To(row) + within * (To(row + 1) - To(row));
    }

    static ChatTurnMap() => AffectsRender<ChatTurnMap>(
        TrackBrushProperty, MarkBrushProperty, ViewportFillBrushProperty, ViewportBrushProperty, ActiveMarkBrushProperty);

    bool GetScale(out double extent, out double height, out double inset) {
        extent = Extent;
        height = ScaleHeight;
        inset = 0;
        if (Scroll is not { } scroll || Panel?.TranslatePoint(default, scroll) is not { } origin
            || extent <= 0 || height <= 0) return false;
        inset = origin.Y + scroll.Offset.Y;
        return true;
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        _markYs.Clear();
        HighlightedY = null;
        // Paint the whole gutter so the pointer can hover and click between marks.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var trackHeight = Bounds.Height - 2 * Inset;
        if (ScaleHeight <= 0 || Bounds.Width <= 0) return;

        var hasMarks = HasMarks;
        var pill = Scrolls ? Viewport() : null;
        if (TrackBrush is { } trackBrush) DrawTrack(context, trackBrush, trackHeight);
        if (!hasMarks) {
            if (pill is not { } thumb || ViewportBrush is not { } thumbBrush) return;
            var thumbWidth = Math.Min(IsWide ? 8 : 5, Math.Max(0, Bounds.Width - 8));
            var thumbFill = IsWide ? thumbBrush : (MarkBrush ?? thumbBrush);
            if (thumbWidth > 0)
                context.DrawRectangle(thumbFill, null,
                    new Rect((Bounds.Width - thumbWidth) / 2, thumb.Top, thumbWidth, thumb.Height), thumbWidth / 2, thumbWidth / 2);
            return;
        }
        var pillWidth = Math.Min(IsWide ? 14 : 10, Math.Max(0, Bounds.Width - 8));
        Rect? pillRect = pill is { } viewport && pillWidth > 0
            ? new Rect((Bounds.Width - pillWidth) / 2, viewport.Top, pillWidth, viewport.Height) : null;
        var radius = pillWidth / 2;
        if (pillRect is { } fill) context.DrawRectangle(ViewportFillBrush, null, fill, radius, radius);
        DrawMarks(context, pillRect, radius);
        if (pillRect is { } rim && ViewportBrush is { } viewportBrush)
            context.DrawRectangle(null, new Pen(viewportBrush, 1), rim, radius, radius);
    }

    void DrawTrack(DrawingContext context, IBrush brush, double trackHeight) {
        const double width = 3;
        const double dot = 2;
        const double pitch = 5;
        var x = (Bounds.Width - width) / 2;
        var split = LoadedTop() is { } top ? Math.Clamp(top, Inset, Inset + trackHeight) : Inset;
        for (var y = Inset; y + dot <= split; y += pitch)
            context.DrawRectangle(brush, null, new Rect(x, y, width, dot), 1, 1);
        if (Inset + trackHeight - split > 0)
            context.DrawRectangle(brush, null, new Rect(x, split, width, Inset + trackHeight - split), 1.5, 1.5);
    }

    /// Where the rows loaded so far begin on the map, when history before them is not loaded yet.
    internal double? LoadedTop() {
        if (Panel is not { } panel || !GetScale(out var extent, out var height, out var inset)) return null;
        var reserve = RowStart(panel, 0);
        return reserve > 0 ? Edge + Math.Clamp((reserve + inset) / extent * height, 0, height) : null;
    }

    /// Whether the point is over the stretch that stands for history not loaded yet.
    internal bool OverUnloaded(Point point) => LoadedTop() is { } top && point.Y < top - RimGap;

    readonly record struct Mark(double Y, double Length, bool Multiple, bool Folded, bool Hovered);

    // Every mark shows, also inside the pill: those within it are cut to its rounded interior and those beside
    // it keep clear of its rim, so the pill's outline stays whole wherever a turn starts.
    void DrawMarks(DrawingContext context, Rect? pill, double radius) {
        var marks = Marks();
        if (marks.Count == 0 || MarkBrush is not { } ink) return;
        var activeInk = ActiveMarkBrush ?? ViewportBrush ?? ink;
        foreach (var mark in marks) {
            _markYs.Add(mark.Y);
            if (mark.Hovered) HighlightedY = mark.Y;
        }
        if (pill is not { } bounds) {
            foreach (var mark in marks) DrawMark(context, mark, mark.Hovered ? activeInk : ink);
            return;
        }
        var inner = bounds.Deflate(RimGap);
        using (context.PushGeometryClip(new RectangleGeometry(inner) { RadiusX = radius - RimGap, RadiusY = radius - RimGap })) {
            foreach (var mark in marks)
                if (mark.Y + 1.5 > inner.Top && mark.Y - 1.5 < inner.Bottom) DrawMark(context, mark, mark.Hovered ? activeInk : ink);
        }
        var outer = bounds.Inflate(RimGap);
        var beside = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(Bounds.Size)),
            new RectangleGeometry(outer) { RadiusX = radius + RimGap, RadiusY = radius + RimGap });
        using (context.PushGeometryClip(beside)) {
            foreach (var mark in marks)
                if (mark.Y - 1.5 < outer.Top || mark.Y + 1.5 > outer.Bottom) DrawMark(context, mark, mark.Hovered ? activeInk : ink);
        }
    }

    void DrawMark(DrawingContext context, Mark mark, IBrush ink) {
        var x = (Bounds.Width - mark.Length) / 2;
        if (mark.Folded) {
            context.DrawRectangle(null, new Pen(ink, 1), new Rect(x, mark.Y - 1.25, mark.Length, 2.5), 1.25, 1.25);
            return;
        }
        var thickness = mark.Multiple ? 2.5 : 1.75;
        context.DrawRectangle(ink, null, new Rect(x, mark.Y - thickness / 2, mark.Length, thickness), thickness / 2, thickness / 2);
    }

    List<Mark> Marks() {
        var marks = new List<Mark>();
        if (Index?.Starts is not { Count: > 1 } starts || Panel is not { } panel
            || !GetScale(out var extent, out var height, out var inset)) return marks;
        var buckets = Buckets(height);
        var wide = Math.Min(10, Bounds.Width - 12);
        var width = IsWide ? wide : Math.Min(5, wide);
        if (width <= 0) return marks;
        var step = height / buckets;
        var next = 0;
        for (var bucket = 0; bucket < buckets && next < starts.Count; bucket++) {
            var start = starts[next];
            var end = extent * (bucket + 1) / buckets - inset;
            if (RowStart(panel, start.ProjectedIndex) >= end) continue;
            var lastRow = RowAt(panel, end);
            var bucketEnd = RowStart(panel, lastRow) < end ? lastRow + 1 : lastRow;
            var after = Math.Max(next + 1, Index.LowerBound(bucketEnd));
            var multiple = after - next > 1;
            var length = multiple || start.Number > 0 ? width : Math.Max(3, width / 2);
            // Drawn where the turn starts, so it meets the pill at the same place after every jump.
            var startY = (RowStart(panel, start.ProjectedIndex) + inset) / extent * height;
            var y = Edge + Math.Clamp(startY, bucket * step, (bucket + 1) * step - 0.01);
            marks.Add(new(y, length, multiple, start.Folded, Hovered >= next && Hovered < after));
            next = after;
        }
        return marks;
    }

    /// Whether this point is on the viewport pill, which drags the view and lists the turns on a click. Its
    /// marks show where turns start in view but don't jump, since those turns are already on screen.
    internal bool OnPill(Point point) => HasMarks && Scrolls && Viewport() is { } pill
        && point.Y >= pill.Top && point.Y <= pill.Top + pill.Height;

    /// The bounds of the viewport pill, caps included, which the pointer drags as it would a scrollbar thumb.
    internal (double Top, double Height)? Viewport() {
        var extent = Extent;
        var height = ScaleHeight;
        if (Scroll is not { } scroll || extent <= 0 || height <= 0) return null;
        var top = Translate(scroll.Offset.Y, toHeld: true);
        var bottom = Translate(scroll.Offset.Y + scroll.Viewport.Height, toHeld: true);
        var minHeight = HasMarks ? 6 : 10;
        var viewportHeight = Math.Clamp((bottom - top) / extent * height, Math.Min(minHeight, height), height);
        var straightTop = Edge + Math.Clamp(top / extent * height, 0, height - viewportHeight);
        return (straightTop - CapRoom, viewportHeight + 2 * CapRoom);
    }

    /// The scroll offset that brings the viewport pill's top to this point of the map.
    internal double OffsetAt(double viewportTop) {
        var height = ScaleHeight;
        if (height <= 0 || Scroll is not { } scroll || Viewport() is not { } pill) return 0;
        var straightTop = viewportTop + CapRoom - Edge;
        // A pill held to its minimum height runs out of travel before the transcript does, so its last stop is the end.
        if (straightTop >= height - (pill.Height - 2 * CapRoom) - 0.5) return scroll.ScrollBarMaximum.Y;
        return Translate(straightTop / height * Extent, toHeld: false);
    }

    static int Buckets(double height) => Math.Clamp((int)(height / 4), 1, MaxBuckets);

    internal int BucketAt(double y) {
        var height = ScaleHeight;
        if (height <= 0) return 0;
        var buckets = Buckets(height);
        return Math.Clamp((int)((y - Edge) / height * buckets), 0, buckets - 1);
    }

    /// The start whose turn holds the transcript line at this distance below the top of the viewport.
    internal int DestinationInView(double line) {
        if (Index?.Starts is not { Count: > 0 } || Scroll is not { } scroll || Panel is not { } panel
            || !GetScale(out _, out _, out var inset)) return -1;
        return Index.StartAt(panel.ProjectedRowAt(scroll.Offset.Y + line - inset));
    }

    /// The turn whose mark is under the point or just beside it, or -1 over bare track, where a click moves the
    /// view as a scrollbar's track does.
    internal int DestinationAt(Point point) {
        if (Index?.Starts is not { Count: > 1 } || Panel is null || !GetScale(out _, out var height, out _)) return -1;
        var buckets = Buckets(height);
        var bucket = BucketAt(point.Y);
        var below = point.Y - Edge > (bucket + 0.5) * height / buckets;
        foreach (var near in new[] { bucket, below ? bucket + 1 : bucket - 1, below ? bucket - 1 : bucket + 1 }) {
            if (near >= 0 && near < buckets && MarkIn(near) is var at and >= 0) return at;
        }
        return -1;
    }

    /// How many starts the mark for this one stands for: itself and those after it in the same bucket.
    internal int StartsInMark(int at) {
        if (Index?.Starts is not { } starts || at < 0 || at >= starts.Count || Panel is not { } panel
            || !GetScale(out var extent, out var height, out var inset)) return 1;
        var buckets = Buckets(height);
        var y = RowStart(panel, starts[at].ProjectedIndex) + inset;
        var bucket = Math.Clamp((int)(y / extent * buckets), 0, buckets - 1);
        var bottom = extent * (bucket + 1) / buckets - inset;
        var end = at + 1;
        while (end < starts.Count && RowStart(panel, starts[end].ProjectedIndex) < bottom) end++;
        return end - at;
    }

    // A mark stands for the first turn that starts in its bucket, so pointing at it names that turn.
    int MarkIn(int bucket) {
        if (Index?.Starts is not { Count: > 1 } starts || Panel is not { } panel
            || !GetScale(out var extent, out var height, out var inset)) return -1;
        var buckets = Buckets(height);
        var top = extent * bucket / buckets - inset;
        var bottom = extent * (bucket + 1) / buckets - inset;
        var first = Index.LowerBound(RowAt(panel, top));
        while (first < starts.Count && RowStart(panel, starts[first].ProjectedIndex) < top) first++;
        return first < starts.Count && RowStart(panel, starts[first].ProjectedIndex) < bottom ? first : -1;
    }
}
