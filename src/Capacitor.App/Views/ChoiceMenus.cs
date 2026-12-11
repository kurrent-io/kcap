using Lucide.Avalonia;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Capacitor.App.Views;

/// Chrome shared by the launcher's pickers: a kcapPanel Flyout of ghost rows, the choice marked
/// by SelectionCheck in every menu. The extension members resolve theme brushes from the control
/// that hosts the menu.
internal static class ChoiceMenus {
    /// Share of the window's height a panel may take before its rows scroll.
    internal const double MaxHeightFraction = 0.7;

    /// Left-aligned: a menu wider than its chip, centred, overhangs the composer's left edge.
    /// The kcapPanel presenter turns its own scrolling off, so the rows scroll here, capped against
    /// the anchor's window for as long as the panel is open.
    internal static Flyout PanelFlyout(Control content, double minWidth) {
        var scroller = new ScrollViewer {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var host = new Border { Child = scroller, MinWidth = minWidth };
        var flyout = new Flyout {
            Placement = PlacementMode.BottomEdgeAlignedLeft, Content = host,
            // A few pixels of air between the chip and the panel — flush looks glued on.
            VerticalOffset = 6,
        };
        flyout.FlyoutPresenterClasses.Add("kcapPanel");
        CapToWindow(flyout, host);
        return flyout;
    }

    /// Keeps <paramref name="host"/> within MaxHeightFraction of the anchor's window while the
    /// flyout is open, following resizes; the host's content must scroll what no longer fits.
    internal static void CapToWindow(Flyout flyout, Control host) {
        TopLevel? window = null;
        void Cap(object? sender, AvaloniaPropertyChangedEventArgs e) {
            if (e.Property == TopLevel.ClientSizeProperty) host.MaxHeight = window!.ClientSize.Height * MaxHeightFraction;
        }
        flyout.Opening += (_, _) => {
            window = TopLevel.GetTopLevel(flyout.Target);
            if (window is null) return;
            host.MaxHeight = window.ClientSize.Height * MaxHeightFraction;
            window.PropertyChanged += Cap;
        };
        flyout.Closed += (_, _) => {
            if (window is not null) window.PropertyChanged -= Cap;
            window = null;
        };
    }

    internal static Button ChoiceRow(this Control scope, string label, bool selected, Action pick) {
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        body.Children.Add(new TextBlock {
            Text = label, FontSize = TypeScale.Body, Foreground = scope.Brush("KcapTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        });
        var check = scope.SelectionCheck(selected);
        Grid.SetColumn(check, 1);
        body.Children.Add(check);
        var row = ChoiceButton(body, pick);
        AutomationProperties.SetName(row, ChoiceName(label, selected));
        return row;
    }

    /// The check mark is drawn only, so the selection has to be spoken in the row's name.
    internal static string ChoiceName(string? label, bool selected) => selected ? $"{label}, selected" : label ?? "";

    internal static AppIcon SelectionCheck(this Control scope, bool selected) => new() {
        Kind = LucideIconKind.Check, Size = 14, IsVisible = selected,
        Foreground = scope.Brush("KcapInfoBrush"), Margin = new Thickness(12, 0, 0, 0),
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
    };

    internal static Button ChoiceButton(object content, Action pick) {
        var row = new Button {
            Content = content,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            // Stretch: left-aligned content stays content-sized and never pushes a trailing pill
            // to the row's right edge (repo list badges).
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8),
        };
        row.Classes.Add("kcapGhost");
        row.Click += (_, _) => pick();
        return row;
    }

    internal static Border ChoiceSeparator(this Control scope) => new() {
        Height = 1, Margin = new Thickness(8, 4),
        Background = scope.Brush("KcapBorderBrush"),
    };

    internal static IBrush Brush(this Control scope, string key) => (IBrush)scope.FindResource(key)!;
}
