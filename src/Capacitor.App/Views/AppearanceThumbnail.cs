using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace Capacitor.App.Views;

public sealed class AppearanceThumbnail : Control {
    public static readonly StyledProperty<DesktopColorScheme> SchemeProperty =
        AvaloniaProperty.Register<AppearanceThumbnail, DesktopColorScheme>(nameof(Scheme));

    public static readonly StyledProperty<DesktopLookAndFeel> LookAndFeelProperty =
        AvaloniaProperty.Register<AppearanceThumbnail, DesktopLookAndFeel>(nameof(LookAndFeel));

    public static readonly StyledProperty<bool> FollowActiveLookAndFeelProperty =
        AvaloniaProperty.Register<AppearanceThumbnail, bool>(nameof(FollowActiveLookAndFeel), defaultValue: true);

    public static readonly StyledProperty<bool> FollowActiveThemeProperty =
        AvaloniaProperty.Register<AppearanceThumbnail, bool>(nameof(FollowActiveTheme));

    public DesktopColorScheme Scheme {
        get => GetValue(SchemeProperty);
        set => SetValue(SchemeProperty, value);
    }

    public DesktopLookAndFeel LookAndFeel {
        get => GetValue(LookAndFeelProperty);
        set => SetValue(LookAndFeelProperty, value);
    }

    public bool FollowActiveLookAndFeel {
        get => GetValue(FollowActiveLookAndFeelProperty);
        set => SetValue(FollowActiveLookAndFeelProperty, value);
    }

    public bool FollowActiveTheme {
        get => GetValue(FollowActiveThemeProperty);
        set => SetValue(FollowActiveThemeProperty, value);
    }

    static AppearanceThumbnail() =>
        AffectsRender<AppearanceThumbnail>(SchemeProperty, LookAndFeelProperty, FollowActiveLookAndFeelProperty, FollowActiveThemeProperty);

    public AppearanceThumbnail() {
        ResourcesChanged += (_, _) => InvalidateVisual();
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    sealed class Sample(ResourceDictionary palette, bool light) {
        public IBrush Canvas { get; } = Brush("KcapCanvasBrush", palette);
        public IBrush Surface { get; } = Brush("KcapSurfaceBrush", palette);
        public IBrush Rail { get; } = Brush("KcapSurfaceRaisedBrush", palette);
        public IBrush Ink { get; } = Brush("KcapMutedBrush", palette);
        public IBrush Subtle { get; } = Brush("KcapBorderStrongBrush", palette);
        public IBrush Selection { get; } = Brush("KcapSelectionBrush", palette);
        public IBrush Accent { get; } = Brush("KcapInfoBrush", palette);
        public IBrush Primary { get; } = Brush("KcapPrimaryBrush", palette);
        public IBrush ModernSelection { get; } = new ImmutableSolidColorBrush(light ? Color.FromRgb(0xE6, 0xE3, 0xEC) : Color.FromRgb(0x34, 0x36, 0x3C));
        public IBrush ModernActiveInk { get; } = Brush("KcapTextBrush", palette);
        public IBrush ModernDesk { get; } = new ImmutableSolidColorBrush(light ? Color.FromRgb(0xF3, 0xF1, 0xF6) : Color.FromRgb(0x16, 0x17, 0x19));
        public IBrush ModernSidebar { get; } = Brush(light ? "KcapSurfaceBrush" : "KcapCanvasBrush", palette);
        public IBrush DropShadow { get; } = new ImmutableSolidColorBrush(light ? Color.FromArgb(0x20, 0x17, 0x13, 0x20) : Color.FromArgb(0x90, 0x00, 0x00, 0x00));
        public IPen Edge { get; } = new ImmutablePen(Brush("KcapChoiceBorderBrush", palette), 0.75);
        public IPen GlassEdge { get; } = new ImmutablePen(
            new ImmutableSolidColorBrush(light ? Color.FromArgb(0xD8, 0xC1, 0xBA, 0xCB) : Color.FromArgb(0x90, 0x45, 0x47, 0x4E)), 0.75);

        static ImmutableSolidColorBrush Brush(string key, ResourceDictionary source) => new((Color)source[key]!);
    }

    Sample? _light;
    Sample? _dark;

    DesktopLookAndFeel EffectiveLookAndFeel => FollowActiveLookAndFeel
        && Application.Current?.TryGetResource(DesktopModernChrome.LookAndFeelResource, null, out var value) == true
        && value is DesktopLookAndFeel active
            ? active
            : LookAndFeel;

    DesktopColorScheme EffectiveScheme => FollowActiveTheme
        ? (ActualThemeVariant == ThemeVariant.Dark ? DesktopColorScheme.Dark : DesktopColorScheme.Light)
        : Scheme;

    Sample? ResolveSample(bool light) {
        var key = light ? DesktopPalette.LightTheme : DesktopPalette.DarkTheme;
        if (!this.TryFindResource(key, out var found) || found is not ResourceDictionary palette) return null;
        return light ? _light ??= new(palette, light: true) : _dark ??= new(palette, light: false);
    }

    public override void Render(DrawingContext context) {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var style = EffectiveLookAndFeel;
        var scheme = EffectiveScheme;
        using var transform = context.PushTransform(Matrix.CreateScale(Bounds.Width / 100, Bounds.Height / 62));
        using var clip = context.PushClip(new RoundedRect(new Rect(0, 0, 100, 62), 5));
        if (scheme != DesktopColorScheme.Dark && ResolveSample(light: true) is { } lightSample)
            Draw(context, lightSample, style);
        if (scheme == DesktopColorScheme.Light || ResolveSample(light: false) is not { } darkSample) return;
        using var half = context.PushClip(scheme == DesktopColorScheme.Auto ? new Rect(50, 0, 50, 62) : new Rect(0, 0, 100, 62));
        Draw(context, darkSample, style);
    }

    static void Draw(DrawingContext context, Sample colors, DesktopLookAndFeel style) {
        if (style == DesktopLookAndFeel.Modern) DrawModernWindow(context, colors);
        else DrawClassicWindow(context, colors);
    }

    static void DrawClassicWindow(DrawingContext context, Sample colors) {
        context.FillRectangle(colors.Selection, new Rect(0, 0, 100, 62));
        context.DrawRectangle(colors.Rail, colors.Edge, new Rect(7, 10, 89, 57), 4, 4);
        for (var i = 0; i < 3; i++)
            context.DrawEllipse(colors.Subtle, null, new Point(13 + 4 * i, 15), 1, 1);
        context.FillRectangle(colors.Selection, new Rect(10, 24, 18, 5), 2);
        context.FillRectangle(colors.Accent, new Rect(13, 26, 10, 1), 0.5f);
        context.FillRectangle(colors.Subtle, new Rect(13, 33, 12, 2), 1);
        context.FillRectangle(colors.Subtle, new Rect(13, 39, 9, 2), 1);
        context.DrawRectangle(colors.Canvas, colors.Edge, new Rect(31, 19, 70, 49), 3, 3);
        context.FillRectangle(colors.Ink, new Rect(38, 26, 25, 3), 1);
        context.FillRectangle(colors.Subtle, new Rect(38, 35, 49, 2), 1);
        context.FillRectangle(colors.Subtle, new Rect(38, 40, 34, 2), 1);
        context.DrawRectangle(colors.Rail, colors.Edge, new Rect(38, 49, 54, 9), 2, 2);
    }

    static void DrawModernWindow(DrawingContext context, Sample colors) {
        context.FillRectangle(colors.ModernDesk, new Rect(0, 0, 100, 62));
        context.FillRectangle(colors.DropShadow, new Rect(5, 6.5, 22, 51), 5.5f);
        context.DrawRectangle(colors.ModernSidebar, colors.GlassEdge, new Rect(4.5, 5, 22, 51), 5.5, 5.5);
        for (var i = 0; i < 3; i++)
            context.DrawEllipse(colors.Subtle, null, new Point(9.5 + 3.6 * i, 10.5), 1, 1);
        context.FillRectangle(colors.ModernSelection, new Rect(7.5, 17.5, 16, 5.5), 2.2f);
        context.FillRectangle(colors.ModernActiveInk, new Rect(10, 19.6, 9.5, 1.3), 0.65f);
        context.FillRectangle(colors.Subtle, new Rect(10, 27, 11, 1.8), 0.9f);
        context.FillRectangle(colors.Subtle, new Rect(10, 32.5, 8.5, 1.8), 0.9f);

        context.FillRectangle(colors.DropShadow, new Rect(29.5, 6.5, 42, 51), 5.5f);
        context.DrawRectangle(colors.Surface, colors.GlassEdge, new Rect(29, 5, 42, 51), 5.5, 5.5);
        context.FillRectangle(colors.Ink, new Rect(33, 10, 18, 2.6), 1.3f);
        context.FillRectangle(colors.Subtle, new Rect(33, 19, 32, 2), 1);
        context.FillRectangle(colors.Subtle, new Rect(33, 24, 22, 2), 1);
        context.FillRectangle(colors.Rail, new Rect(45, 30, 22, 6), 3f);

        context.FillRectangle(colors.DropShadow, new Rect(33, 42.5, 35, 10), 5f);
        context.DrawRectangle(colors.Rail, colors.GlassEdge, new Rect(32.5, 41, 35, 10), 5, 5);
        context.DrawEllipse(colors.Primary, null, new Point(63, 46), 2.4, 2.4);

        context.FillRectangle(colors.DropShadow, new Rect(74.5, 6.5, 21, 51), 5.5f);
        context.DrawRectangle(colors.ModernSidebar, colors.GlassEdge, new Rect(74, 5, 21, 51), 5.5, 5.5);
        context.FillRectangle(colors.Ink, new Rect(78, 10, 12, 2), 1);
        context.FillRectangle(colors.Rail, new Rect(77.5, 16, 14, 9), 2.5f);
        context.FillRectangle(colors.Subtle, new Rect(78, 29, 11, 1.8), 0.9f);
        context.FillRectangle(colors.Subtle, new Rect(78, 34, 9, 1.8), 0.9f);
    }
}
