using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lucide.Avalonia;

namespace Capacitor.App.Views;

/// Lists the window's commands that can run now, filtered by what is typed. Focus never leaves the
/// query box: the rows are not focusable, and the arrow keys move a highlight that is announced.
public sealed partial class CommandPalette : UserControl, IDisposable {
    readonly CommandPaletteEntry[] _entries = [];
    readonly IReadOnlyDictionary<string, string> _headingDetails = new Dictionary<string, string>();
    readonly CompositeDisposable _watch = new();
    readonly List<Button> _rows = [];
    (CommandPaletteEntry Entry, string Title)[]? _results;
    Button? _selected;
    bool _refreshQueued;
    string _filtered = "";

    public CommandPalette() => InitializeComponent();

    /// <param name="headingDetails">Text shown beside a group's heading, such as the session a group acts on.</param>
    internal CommandPalette(IEnumerable<CommandPaletteEntry> entries, IReadOnlyDictionary<string, string>? headingDetails = null) : this() {
        _entries = entries.ToArray();
        if (headingDetails is not null) _headingDetails = headingDetails;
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
        _filtered = Query.Text ?? "";
        var terms = _filtered.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = _entries.Where(entry => entry.IsAvailable)
            .Select(entry => (Entry: entry, entry.Title))
            .Where(match => terms.All(term => match.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                || match.Entry.Scope.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (_results is not null && matches.SequenceEqual(_results) && !resetSelection) return;

        var before = _selected?.DataContext;
        var previous = resetSelection ? null : before;
        // A new query starts from the top, so the first match, which Enter runs, is in view.
        if (resetSelection) ResultsScroll.Offset = default;
        _results = matches;
        _selected = null;
        _rows.Clear();
        Results.Children.Clear();
        foreach (var group in matches.GroupBy(match => match.Entry.Scope)) {
            if (Results.Children.Count > 0) Results.Children.Add(new Border { Classes = { "paletteDivider" } });
            Results.Children.Add(Heading(group.Key));
            foreach (var match in group) AddRow(match.Entry, match.Title);
        }

        if ((_rows.FirstOrDefault(row => ReferenceEquals(row.DataContext, previous)) ?? _rows.FirstOrDefault()) is { } selected) {
            Select(selected);
            // The rows were rebuilt, so the selection may have moved out of view.
            Dispatcher.UIThread.Post(() => {
                if (ReferenceEquals(_selected, selected)) selected.BringIntoView();
            }, DispatcherPriority.Loaded);
            // Typing can change what Enter runs; say so, but not on every keystroke that keeps it.
            if (!ReferenceEquals(selected.DataContext, before)) AnnounceSelection();
        }
        var empty = matches.Length == 0;
        if (empty && !EmptyResults.IsVisible) LiveAnnouncer.Polite(this, EmptyResults.Text!);
        EmptyResults.IsVisible = empty;
    }

    /// The group a row belongs to as it is read out, with the subject a group names: "Session: Fix the build".
    string ScopeName(string scope) => _headingDetails.TryGetValue(scope, out var detail) ? $"{scope}: {detail}" : scope;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        // Said once the query box has focus and its name has been read: what Enter would run.
        Dispatcher.UIThread.Post(AnnounceSelection, DispatcherPriority.Background);
    }

    void AnnounceSelection() {
        if (_selected?.DataContext is CommandPaletteEntry entry)
            LiveAnnouncer.Polite(this, $"{AutomationProperties.GetName(_selected)}, {ScopeName(entry.Scope)}");
    }

    Control Heading(string scope) {
        var heading = new TextBlock { Text = scope.ToUpperInvariant(), Classes = { "eyebrow" } };
        AutomationProperties.SetName(heading, ScopeName(scope));
        AutomationProperties.SetHeadingLevel(heading, 2);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), ColumnSpacing = 6, Margin = new Thickness(10, 4, 10, 2) };
        row.Children.Add(heading);
        if (_headingDetails.TryGetValue(scope, out var detail)) {
            // The heading already reads as "Session: <title>"; the separator and detail are not read again.
            string[] parts = ["·", detail];
            for (var i = 0; i < parts.Length; i++) {
                var part = new TextBlock { Text = parts[i], Classes = { "paletteHeadingDetail" } };
                AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw);
                Grid.SetColumn(part, i + 1);
                row.Children.Add(part);
            }
        }
        return row;
    }

    void AddRow(CommandPaletteEntry entry, string title) {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 10 };
        content.Children.Add(new AppIcon { Kind = entry.Icon, Size = 16, Classes = { "paletteIcon" } });
        var label = new TextBlock { Text = title, Classes = { "paletteTitle" } };
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        // As in the rail's help menu, a row that opens the browser carries the external-link mark.
        if (entry.OpensInBrowser) {
            var opens = new AppIcon { Kind = LucideIconKind.ExternalLink, Size = 12, Margin = new Thickness(-4, 0, 0, 0), Classes = { "paletteIcon" } };
            Grid.SetColumn(opens, 2);
            opens.HorizontalAlignment = HorizontalAlignment.Left;
            content.Children.Add(opens);
        }
        if (entry.Shortcut is { } shortcut) {
            var hint = new TextBlock { Text = shortcut, Classes = { "paletteShortcut" } };
            Grid.SetColumn(hint, 3);
            content.Children.Add(hint);
        }
        var row = new Button { Content = content, DataContext = entry, Classes = { "kcapGhost", "paletteResult" } };
        AutomationProperties.SetName(row, title);
        if (entry.Shortcut is { } key) AutomationProperties.SetAcceleratorKey(row, key);
        row.PointerMoved += (_, _) => Select(row);
        row.Click += (_, _) => Run(entry);
        _rows.Add(row);
        Results.Children.Add(row);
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
                // TextChanged is raised after the input that caused it, so text typed just before Enter may not be filtered yet.
                if ((Query.Text ?? "") != _filtered) Refresh(resetSelection: true);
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
        AnnounceSelection();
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
