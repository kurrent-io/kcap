using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App.Views;

/// <see cref="MainWindow"/> keeps its menu (off macOS), sidebar toggle, back and forward in one place at the window's
/// top-left; while the rail is collapsed they take a title-bar row over the content, and a header attached
/// here starts below that row. The header keeps its full width and its leading edge, so the title lines up
/// with the content under it rather than with the controls. Outside a MainWindow nothing floats there and the
/// header keeps its own padding.
public static class RailClearance {
    // macOS draws its window buttons at a size the UI zoom does not change. MacTitleBar reads where
    // the zoom button actually sits; until that frame arrives these match the unified title bar,
    // centre 26pt down with the button ending at x=79. The islands start at twice that centre, so
    // the lights sit in the middle of the band. The toggle keeps a 20pt gap from that edge to its
    // own centre, at any zoom; only its size scales.
    static readonly bool BesideWindowButtons = OperatingSystem.IsMacOS();
    const double ToggleCentrePastZoom = 20;

    public static readonly double ButtonSize = BesideWindowButtons ? 24 : 30;
    public const double Spacing = 4;
    public const double ToggleGap = 14;
    const double Gap = 10;

    /// Where Modern's islands start; the controls centre in the gap above them rather than overhang the rail.
    public const double ModernIslandTop = 52;

    /// The toggle's top-left in the content's units, which the UI zoom scales.
    public static Point ButtonOrigin(bool modern, double scale) => BesideWindowButtons
        ? new((MacTitleBar.ZoomRight + ToggleCentrePastZoom) / scale - ButtonSize / 2,
            MacTitleBar.ButtonCenterY / scale - ButtonSize / 2)
        : new(12, modern ? (ModernIslandTop - ButtonSize) / 2 : 7);

    /// How far down a header whose top sits <paramref name="contentTop"/> below the window's top pads to clear
    /// the controls, in content units. Windows already starts the content below its caption buttons, which the
    /// controls share a row with, so there the header's own padding is usually enough.
    public static double Top(double scale, bool modern, double contentTop) =>
        Math.Max(0, ButtonOrigin(modern, scale).Y + ButtonSize + Gap - contentTop);

    public static void Attach(Control view, Border header) {
        var own = header.Padding;
        MainWindow? window = null;

        void Apply() => header.Padding = window?.RailClearanceTop is > 0 and var top
            ? new Thickness(own.Left, Math.Max(own.Top, top), own.Right, own.Bottom)
            : own;

        void OnChanged(object? sender, EventArgs e) => Apply();

        void OnAttached() {
            window = TopLevel.GetTopLevel(view) as MainWindow;
            if (window is not null) window.RailClearanceChanged += OnChanged;
            Apply();
        }

        // A template part is already in the tree when its control first sees it.
        if (view.IsAttachedToVisualTree()) OnAttached();
        view.AttachedToVisualTree += (_, _) => OnAttached();
        view.DetachedFromVisualTree += (_, _) => {
            if (window is not null) window.RailClearanceChanged -= OnChanged;
            window = null;
            Apply();
        };
    }
}
