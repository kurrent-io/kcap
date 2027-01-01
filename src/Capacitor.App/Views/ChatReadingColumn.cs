using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Capacitor.App.Views;

/// Sizes a chat view's column: the whole chat, less a gutter either side, until a line of the agent's
/// prose would run past <see cref="MeasureCharacters"/> average characters; from there the column keeps
/// that width and centres. The width follows the reading font, so Inter and monospace both read at the same
/// line length. The composer and every row share the column, so the eye returns to one left edge. While the
/// window's rail and the session's work context are both hidden, by their toggles or by Focus mode, the
/// column grows to <see cref="WideMeasureCharacters"/>.
public sealed class ChatReadingColumn {
    /// About as wide as ChatGPT's column at this prose size: wide enough for code and tool cards, short
    /// enough that the eye finds the next line. It is an average, so a line of narrow letters fits a few more.
    internal const int MeasureCharacters = 100;

    /// The measure while the chat has the window to itself, with the rail and work context hidden.
    internal const int WideMeasureCharacters = 140;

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
            if (_window is not null) _window.RailChanged -= OnRailChanged;
            _window = TopLevel.GetTopLevel(view) as MainWindow;
            if (_window is not null) _window.RailChanged += OnRailChanged;
            Apply();
        };
        view.DetachedFromVisualTree += (_, _) => {
            _readingFamily?.Dispose();
            _readingFamily = null;
            if (_window is not null) _window.RailChanged -= OnRailChanged;
            _window = null;
        };
        items.SizeChanged += (_, _) => Apply();
        view.PropertyChanged += (_, e) => {
            if (e.Property == ContextHiddenProperty) Apply();
        };
        Apply();
    }

    public static ChatReadingColumn Attach(ChatTabView view, ItemsControl items, Control composerContent) =>
        new(view, items, composerContent);

    /// The column's widest, in place of the reading font's measure; null returns to the font's.
    internal void UseMeasure(double? width) {
        _measureOverride = width;
        Apply();
    }

    /// Whether a session view's work context is hidden. <see cref="ContextPaneSizing"/> sets it on the
    /// session view and every chat inside inherits it, a subagent's chat opened later included.
    internal static readonly AttachedProperty<bool> ContextHiddenProperty =
        AvaloniaProperty.RegisterAttached<ChatReadingColumn, Control, bool>("ContextHidden", inherits: true);

    bool HasWindowToItself => _view.GetValue(ContextHiddenProperty) && _window is { IsRailHidden: true };

    /// The widest the column grows: <see cref="MeasureCharacters"/> of the reading font's average
    /// character, or <see cref="WideMeasureCharacters"/> while the rail and work context are hidden, plus
    /// the topic rail every agent row is indented by.
    internal double Measure => _measureOverride ?? (double.IsNaN(_character)
        ? double.PositiveInfinity
        : Width(_character, HasWindowToItself ? WideMeasureCharacters : MeasureCharacters));

    void OnRailChanged(object? sender, EventArgs e) => Apply();

    /// Reports the column's widest beside a rail or work context, now and whenever the reading font changes.
    internal static IDisposable FollowMeasure(Control view, Action<double> apply) =>
        view.GetResourceObservable(ReadingFamilyKey).Subscribe(family => apply(Width(CharacterWidth(view, family), MeasureCharacters)));

    static double Width(double character, int characters) => Math.Ceiling(character * characters) + ChatVirtualizingPanel.RailWidth;

    static double CharacterWidth(Control view, object? readingFamily) {
        var family = readingFamily as FontFamily ?? view.GetValue(TextElement.FontFamilyProperty);
        var size = view.TryFindResource(ProseSizeKey, out var found) && found is double d ? d : FallbackProseSize;
        using var layout = new TextLayout(Sample, new Typeface(family), size, null);
        return layout.WidthIncludingTrailingWhitespace / Sample.Length;
    }

    void OnReadingFamily(object? value) {
        _character = CharacterWidth(_view, value);
        Apply();
    }

    void Apply() {
        var column = Math.Max(0, Math.Min(Measure, _items.Bounds.Width - 2 * Gutter));
        _tail?.ColumnWidth = column;
        _composerContent.MaxWidth = column;
    }
}
