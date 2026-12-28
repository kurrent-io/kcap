using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

public partial class UsageAwaitingReading : UserControl {
    /// Off where a banner beside it already says why the account is not reporting.
    public static readonly StyledProperty<bool> ShowsDetailProperty =
        AvaloniaProperty.Register<UsageAwaitingReading, bool>(nameof(ShowsDetail), defaultValue: true);

    public bool ShowsDetail {
        get => GetValue(ShowsDetailProperty);
        set => SetValue(ShowsDetailProperty, value);
    }

    public UsageAwaitingReading() => InitializeComponent();
}
