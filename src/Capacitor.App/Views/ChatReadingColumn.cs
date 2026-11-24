using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Capacitor.App.Views;

/// Sizes a chat view's column: the whole chat, less a gutter either side, until a line of the agent's
/// prose would run past <see cref="MeasureCharacters"/> average characters; from there the column keeps
/// that width and centres. The width follows the reading font, so Inter and monospace both read at the same
/// line length. The composer and every row share the column, so the eye returns to one left edge. In a
/// window's Focus mode, with the rail and work context hidden, the column grows to
/// <see cref="FocusModeMeasureCharacters"/>.
public sealed class ChatReadingColumn {
    /// About as wide as ChatGPT's column at this prose size: wide enough for code and tool cards, short
    /// enough that the eye finds the next line. It is an average, so a line of narrow letters fits a few more.
    internal const int MeasureCharacters = 100;

    /// The measure in Focus mode, where the chat has the window to itself.
    internal const int FocusModeMeasureCharacters = 140;

    /// What a chat narrower than the measure leaves either side of its column.
    internal const double Gutter = 22;

    // Running prose rather than a pangram: a pangram over-weights rare, wide letters like w, m and q.
    const string Sample =
        "The agent read the failing test, traced the error to a missing null check in the parser, " +
        "and proposed a small fix with a regression test that covers the empty input case as well.";

    const string ReadingFamilyKey = "KcapReadingFamily";
    const string ProseSizeKey = "KcapFontSizeLarge";
    const double FallbackProseSize = 15;

    readonly ChatTabView _view;
    readonly ItemsControl _items;
    readonly Control _composerContent;
    ChatTailPanel? _tail;
    IDisposable? _readingFamily;
    MainWindow? _window;
    double _character = double.NaN;
    double? _measureOverride;

    ChatReadingColumn(ChatTabView view, ItemsControl items, Control composerContent) {
        _view = view;
        _items = items;
        _composerContent = composerContent;

        items.TemplateApplied += (_, e) => {
            _tail = e.NameScope.Find<ChatTailPanel>("ChatTail");
            Apply();
        };
        view.AttachedToVisualTree += (_, _) => {
            _readingFamily?.Dispose();
            _readingFamily = view.GetResourceObservable(ReadingFamilyKey).Subscribe(OnReadingFamily);
            if (_window is not null) _window.FocusModeChanged -= OnFocusModeChanged;
            _window = TopLevel.GetTopLevel(view) as MainWindow;
            if (_window is not null) _window.FocusModeChanged += OnFocusModeChanged;
            Apply();
        };
        view.DetachedFromVisualTree += (_, _) => {
            _readingFamily?.Dispose();
            _readingFamily = null;
            if (_window is not null) _window.FocusModeChanged -= OnFocusModeChanged;
            _window = null;
        };
        items.SizeChanged += (_, _) => Apply();
        Apply();
    }

    public static ChatReadingColumn Attach(ChatTabView view, ItemsControl items, Control composerContent) =>
        new(view, items, composerContent);

    /// The column's widest, in place of the reading font's measure; null returns to the font's.
    internal void UseMeasure(double? width) {
        _measureOverride = width;
        Apply();
    }

    /// The widest the column grows: <see cref="MeasureCharacters"/> of the reading font's average
    /// character, or <see cref="FocusModeMeasureCharacters"/> in Focus mode, plus the topic rail every
    /// agent row is indented by.
    internal double Measure => _measureOverride ?? (double.IsNaN(_character)
        ? double.PositiveInfinity
        : Math.Ceiling(_character * (_window?.IsInFocusMode == true ? FocusModeMeasureCharacters : MeasureCharacters))
            + ChatVirtualizingPanel.RailWidth);

    void OnFocusModeChanged(object? sender, EventArgs e) => Apply();

    void OnReadingFamily(object? value) {
        var family = value as FontFamily ?? _view.FontFamily;
        var size = _view.TryFindResource(ProseSizeKey, out var found) && found is double d ? d : FallbackProseSize;
        using var layout = new TextLayout(Sample, new Typeface(family), size, null);
        _character = layout.WidthIncludingTrailingWhitespace / Sample.Length;
        Apply();
    }

    void Apply() {
        var column = Math.Max(0, Math.Min(Measure, _items.Bounds.Width - 2 * Gutter));
        if (_tail is not null) _tail.ColumnWidth = column;
        _composerContent.MaxWidth = column;
    }
}
