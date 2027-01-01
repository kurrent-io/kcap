using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Capacitor.App.ViewModels.Pages;
using Lucide.Avalonia;

namespace Capacitor.App.Views.Pages;

/// A list page filter: the pick on a field button the page captions, and a flyout that searches every choice, however many accumulate.
public sealed class FilterPicker : Button {
    public static readonly StyledProperty<IReadOnlyList<PageFilterOption>?> ChoicesProperty =
        AvaloniaProperty.Register<FilterPicker, IReadOnlyList<PageFilterOption>?>(nameof(Choices));
    public static readonly StyledProperty<PageFilterOption?> SelectedProperty =
        AvaloniaProperty.Register<FilterPicker, PageFilterOption?>(nameof(Selected), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<string?> CaptionProperty =
        AvaloniaProperty.Register<FilterPicker, string?>(nameof(Caption));
    public static readonly StyledProperty<string?> SearchNameProperty =
        AvaloniaProperty.Register<FilterPicker, string?>(nameof(SearchName));

    public IReadOnlyList<PageFilterOption>? Choices { get => GetValue(ChoicesProperty); set => SetValue(ChoicesProperty, value); }
    public PageFilterOption? Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    /// What the filter narrows by. The page draws it above the button; here it is only spoken.
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    /// Spoken for the panel's search box, whose placeholder is only "Search".
    public string? SearchName { get => GetValue(SearchNameProperty); set => SetValue(SearchNameProperty, value); }

    const double MinPanelWidth = 240;
    const double PanelPadding = 6;

    protected override Type StyleKeyOverride => typeof(Button);

    readonly TextBlock _label = new() { TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

    public FilterPicker() {
        var chevron = new AppIcon { Kind = LucideIconKind.ChevronDown, Size = 14, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        Content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _label, chevron } };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedProperty && change.Property != CaptionProperty) return;
        _label.Text = Selected?.Label;
        AutomationProperties.SetName(this, Caption is null ? Selected?.Label : $"{Caption}: {Selected?.Label}");
        // The button cuts a long title short.
        ToolTip.SetTip(this, Selected is { IsFixed: false } pick ? pick.Label : null);
    }

    protected override void OnClick() {
        base.OnClick();
        var search = new TextBox { Classes = { "kcapField" }, PlaceholderText = "Search", Margin = new Thickness(4, 4, 4, 6) };
        AutomationProperties.SetName(search, SearchName ?? "Search");
        var rows = new ItemsControl { ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()) };
        // Less the panel's own padding and border, so it lines up with the field above it.
        var root = new DockPanel { Margin = new Thickness(PanelPadding), Width = Math.Max(Bounds.Width, MinPanelWidth) - 2 * (PanelPadding + 1) };
        DockPanel.SetDock(search, Dock.Top);
        root.Children.Add(search);
        // Small and centred, so it does not read as a row to pick.
        var empty = new TextBlock {
            Text = "No matches", FontSize = TypeScale.Small, Foreground = this.Brush("KcapMutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(10, 10, 10, 14),
        };
        DockPanel.SetDock(empty, Dock.Top);
        root.Children.Add(empty);
        root.Children.Add(new ScrollViewer { MaxHeight = 320, Content = rows });
        var flyout = ChoiceMenus.PanelFlyout(root, minWidth: 0);
        // Filters sit at the page's right end, where a wider panel opening rightwards would leave the page.
        flyout.Placement = PlacementMode.BottomEdgeAlignedRight;

        void Pick(PageFilterOption choice) {
            Selected = choice;
            flyout.Hide();
            Focus(InputModality.Method());
        }
        var matches = new List<PageFilterOption>();
        Control Row(FilterPickerRow item) {
            var row = this.ChoiceRow(item.Choice.Label, item.Choice == Selected, () => Pick(item.Choice));
            return item.StartsGroup ? new StackPanel { Children = { this.ChoiceSeparator(), row } } : row;
        }
        void Narrow() {
            var q = search.Text?.Trim() ?? "";
            matches = [.. (Choices ?? []).Where(c => q.Length == 0 || c.Label.Contains(q, StringComparison.OrdinalIgnoreCase))];
            var listed = matches.FindIndex(c => !c.IsFixed);
            rows.ItemsSource = matches.Select((c, at) => new FilterPickerRow(c, StartsGroup: at > 0 && at == listed)).ToList();
            empty.IsVisible = matches.Count == 0;
        }
        rows.ItemTemplate = new FuncDataTemplate<FilterPickerRow?>((item, _) => item is null ? null : Row(item));
        search.TextChanged += (_, _) => Narrow();
        search.KeyDown += (_, e) => {
            if (e.Key == Key.Enter && matches.Count > 0) {
                e.Handled = true;
                Pick(matches[0]);
            } else if (e.Key == Key.Down) {
                e.Handled = true;
                FlyoutKeyboard.FocusFirstItem(rows, InputModality.Method(NavigationMethod.Directional));
            }
        };
        root.KeyDown += (_, e) => FlyoutKeyboard.DismissOnEscape(flyout, this, e, InputModality.Method(NavigationMethod.Directional));
        flyout.Opened += (_, _) => search.Focus(InputModality.Method());
        Narrow();
        flyout.ShowAt(this);
    }
}
