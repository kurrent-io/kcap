using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// A reply's time and Copy, shown while the pointer or keyboard focus is on any of its rows, and in a group's chat
/// "Ask about this".
public partial class ReplyFooter : UserControl {
    public static readonly StyledProperty<string?> MetadataProperty =
        AvaloniaProperty.Register<ReplyFooter, string?>(nameof(Metadata));

    public ReplyFooter() {
        InitializeComponent();
        // Whether the reply can be asked about changes with the group's log, so it is asked each time the footer shows.
        ((INotifyCollectionChanged)Classes).CollectionChanged += (_, _) => {
            if (Classes.Contains("revealed")) AskButton.IsVisible = AskOf() is var (asker, item) && asker.CanAskAbout(item);
        };
    }

    /// The sender and full time, for the time's tooltip and what assistive technology reads.
    public string? Metadata {
        get => GetValue(MetadataProperty);
        set => SetValue(MetadataProperty, value);
    }

    (IAskAboutThis Asker, ChatItemViewModel Item)? AskOf() =>
        (DataContext as ChatItemViewModel)?.Reply?.First is { } first
        && this.GetVisualAncestors().OfType<StyledElement>().Select(a => a.DataContext).OfType<IAskAboutThis>().FirstOrDefault() is { } asker
            ? (asker, first) : null;

    void OnAskClick(object? sender, RoutedEventArgs e) {
        if (AskOf() is var (asker, item)) asker.AskAbout(item);
    }
}
