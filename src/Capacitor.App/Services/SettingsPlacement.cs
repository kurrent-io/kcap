using Avalonia;

namespace Capacitor.App.Services;

/// The settings window's fixed size and where it opens. It cannot be resized, so its size follows the
/// text size instead, and it opens over the main window on that window's screen rather than wherever
/// the platform centres an unowned window (the primary monitor).
public static class SettingsPlacement {
    public const double UnscaledWidth = 860;
    public const double UnscaledHeight = 640;

    /// The unscaled size grown with the text size, never larger than the work area in
    /// device-independent units. A text size below 100% keeps the unscaled size.
    public static Size Size(double contentScale, Size? available) => new(
        Fit(UnscaledWidth, contentScale, available?.Width),
        Fit(UnscaledHeight, contentScale, available?.Height));

    /// The top-left that centres a frame of this device-independent size over <paramref name="owner"/>,
    /// kept inside the work area of <paramref name="screen"/>, the screen the owner is on.
    public static PixelPoint CentreOver(PixelRect owner, Size size, ScreenArea screen) {
        var (width, height) = Pixels(size, screen);
        return Inside(new PixelPoint(owner.X + (owner.Width - width) / 2, owner.Y + (owner.Height - height) / 2), size, screen);
    }

    /// The nearest top-left to <paramref name="position"/> that keeps a frame of this size inside the
    /// work area: a window grown with the text size would otherwise hang off the screen's far edges.
    public static PixelPoint Inside(PixelPoint position, Size size, ScreenArea screen) {
        var (width, height) = Pixels(size, screen);
        var area = screen.WorkingArea;
        return new PixelPoint(Clamp(position.X, area.X, area.Right - width), Clamp(position.Y, area.Y, area.Bottom - height));
    }

    static (int Width, int Height) Pixels(Size size, ScreenArea screen) =>
        ((int)Math.Ceiling(size.Width * screen.Scaling), (int)Math.Ceiling(size.Height * screen.Scaling));

    static double Fit(double unscaled, double scale, double? available) =>
        Math.Min(UiScale.Minimum(unscaled, scale, available), available ?? double.MaxValue);

    // A frame wider than the work area starts at its near edge.
    static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(value, max));
}
