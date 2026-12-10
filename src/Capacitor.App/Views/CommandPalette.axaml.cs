using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Capacitor.App.Views;

/// Lists the window's commands that can run now, filtered by what is typed. Focus never leaves the
/// query box: the rows are not focusable, and the arrow keys move a highlight that is announced.
public sealed partial class CommandPalette : UserControl, IDisposable {
    readonly CommandPaletteEntry[] _entries = [];
    readonly CompositeDisposable _watch = new();
    readonly List<Button> _rows = [];
    (CommandPaletteEntry Entry, string Title)[]? _results;
    Button? _selected;
    bool _refreshQueued;

    public CommandPalette() => InitializeComponent();

    internal CommandPalette(IEnumerable<CommandPaletteEntry> entries) : this() {
        _entries = entries.ToArray();
        Refresh();
        foreach (var entry in _entries) {
            entry.Command.CanExecuteChanged += OnCanExecuteChanged;
            _watch.Add(Disposable.Create(() => entry.Command.CanExecuteChanged -= OnCanExecuteChanged));
        }
        var sources = _entries.Select(entry => entry.Source).OfType<Visual>();
        foreach (var visual in sources.SelectMany(source => source.GetSelfAndVisualAncestors()).Distinct()) {
            visual.PropertyChanged += OnSourceChanged;
            _watch.Add(Disposable.Create(() => visual.PropertyChanged -= OnSourceChanged));
        }
        // The window's own shortcuts stay quiet under the palette, and Tab cannot walk out of it.
        AddHandler(KeyDownEvent, (_, e) => e.Handled = true, RoutingStrategies.Bubble);
    }

    internal TextBox QueryField => Query;
    internal event Action? Closed;

    void OnCanExecuteChanged(object? sender, EventArgs e) => QueueRefresh();

    void OnSourceChanged(object? sender, AvaloniaPropertyChangedEventArgs e) {
        if (e.Property == IsVisibleProperty || e.Property == ContentControl.ContentProperty || e.Property == IsEffectivelyEnabledProperty
            || e.Property == Button.CommandProperty || e.Property == Button.CommandParameterProperty) QueueRefresh();
    }

    void QueueRefresh() {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() => {
            _refreshQueued = false;
            if (!_watch.IsDisposed) Refresh();
        });
    }

    void OnQueryChanged(object? sender, TextChangedEventArgs e) => Refresh(resetSelection: true);
    void OnCloseClick(object? sender, RoutedEventArgs e) => Closed?.Invoke();
    void OnBackdropPressed(object? sender, PointerPressedEventArgs e) {
        e.Handled = true;
        Closed?.Invoke();
    }

    void Refresh(bool resetSelection = false) {
        var terms = (Query.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = _entries.Where(entry => entry.IsAvailable)
            .Select(entry => (Entry: entry, entry.Title))
            .Where(match => terms.All(term => match.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                || match.Entry.Scope.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (_results is not null && matches.SequenceEqual(_results) && !resetSelection) return;

        var before = _selected?.DataContext;
        var previous = resetSelection ? null : before;
        _results = matches;
        _selected = null;
        _rows.Clear();
        Results.Children.Clear();
        foreach (var group in matches.GroupBy(match => match.Entry.Scope)) {
            var heading = MetaLabel(group.Key);
            heading.Margin = new Thickness(10, Results.Children.Count == 0 ? 2 : 8, 10, 2);
            AutomationProperties.SetHeadingLevel(heading, 2);
            Results.Children.Add(heading);
            foreach (var match in group) AddRow(match.Entry, match.Title);
        }

        if ((_rows.FirstOrDefault(row => ReferenceEquals(row.DataContext, previous)) ?? _rows.FirstOrDefault()) is { } selected) {
            Select(selected);
            // Typing can change what Enter runs; say so, but not on every keystroke that keeps it.
            if (before is not null && !ReferenceEquals(selected.DataContext, before))
                LiveAnnouncer.Polite(this, AutomationProperties.GetName(selected)!);
        }
        var empty = matches.Length == 0;
        if (empty && !EmptyResults.IsVisible) LiveAnnouncer.Polite(this, EmptyResults.Text!);
        EmptyResults.IsVisible = empty;
    }

    void AddRow(CommandPaletteEntry entry, string title) {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        label.Classes.Add("paletteTitle");
        content.Children.Add(label);
        if (entry.Shortcut is { } shortcut) {
            var hint = MetaLabel(shortcut);
            Grid.SetColumn(hint, 1);
            content.Children.Add(hint);
        }
        var row = new Button { Content = content, DataContext = entry };
        row.Classes.Add("kcapGhost");
        row.Classes.Add("paletteResult");
        AutomationProperties.SetName(row, title);
        if (entry.Shortcut is { } key) AutomationProperties.SetAcceleratorKey(row, key);
        row.PointerMoved += (_, _) => Select(row);
        row.Click += (_, _) => Run(entry);
        _rows.Add(row);
        Results.Children.Add(row);
    }

    static TextBlock MetaLabel(string text) {
        var label = new TextBlock { Text = text };
        label.Classes.Add("paletteMeta");
        return label;
    }

    void Select(Button row) {
        if (ReferenceEquals(_selected, row)) return;
        _selected?.Classes.Remove("highlighted");
        _selected = row;
        row.Classes.Add("highlighted");
    }

    internal void HandleKey(KeyEventArgs e) {
        if (e.KeyModifiers != KeyModifiers.None || !string.IsNullOrEmpty(TextBoxPresenters.Of(Query)?.PreeditText)) return;
        switch (e.Key) {
            case Key.Escape:
                Closed?.Invoke();
                break;
            case Key.Up or Key.Down:
                MoveSelection(e.Key == Key.Down ? 1 : -1);
                break;
            case Key.Enter:
                if (_selected?.DataContext is CommandPaletteEntry entry) Run(entry);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    void MoveSelection(int step) {
        if (_rows.Count == 0) return;
        var index = _selected is null ? 0 : (_rows.IndexOf(_selected) + step + _rows.Count) % _rows.Count;
        var row = _rows[index];
        Select(row);
        row.BringIntoView();
        LiveAnnouncer.Polite(this, AutomationProperties.GetName(row)!);
    }

    void Run(CommandPaletteEntry entry) {
        if (!entry.IsAvailable) {
            Refresh();
            return;
        }
        var parameter = entry.Parameter;
        Closed?.Invoke();
        if (entry.IsAvailable) entry.Command.Execute(parameter);
    }

    public void Dispose() => _watch.Dispose();
}
