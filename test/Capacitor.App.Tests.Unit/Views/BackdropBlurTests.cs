using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Capacitor.App.Views;
using SkiaSharp;

namespace Capacitor.App.Tests.Unit.Views;

public class BackdropBlurTests {
    static SKColor ReadPixel(SKSurface surface, int x, int y) {
        using var snap = surface.Snapshot();
        using var bmp = SKBitmap.FromImage(snap);
        return bmp.GetPixel(x, y);
    }

    [Test]
    [Arguments(1.0f, 46f, false)]
    [Arguments(1.25f, 46.2f, false)]
    [Arguments(1.5f, 46.3f, false)]
    [Arguments(1.65f, 46.7f, false)]
    [Arguments(2.0f, 46f, false)]
    [Arguments(2.0f, 46.5f, false)]
    [Arguments(2.0f, 46f, true)]
    public async Task Partial_redraw_does_not_bleed_border_into_card_glass(float scale, float originX, bool dark) {
        using var surface = SKSurface.Create(new SKImageInfo(600, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        var scrim = dark ? new SKColor(0x17, 0x18, 0x1B, 0xFF) : new SKColor(0xFA, 0xF9, 0xFB, 0xFF);
        var border = dark ? new SKColor(0xBD, 0xBE, 0xBD, 0xFF) : new SKColor(0x48, 0x41, 0x54, 0xFF);
        var tint = dark ? new SKColor(0x20, 0x21, 0x23, 219) : new SKColor(0xFF, 0xFF, 0xFF, 194);
        var cardRect = new SKRect(0, 0, 240, 100);

        // Frame 1: full draw — scrim, card glass, then the card's 1-DIP focus rim border.
        canvas.Clear(scrim);
        canvas.Save();
        canvas.Scale(scale);
        canvas.Translate(originX / scale, 20f / scale);
        BackdropBlur.RenderCard(canvas, cardRect, new CornerRadius(14), tint, dark, gpu: true);
        using (var borderPaint = new SKPaint()) {
            borderPaint.Color = border;
            borderPaint.Style = SKPaintStyle.Stroke;
            borderPaint.StrokeWidth = 1f;
            borderPaint.IsAntialias = true;
            canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, cardRect.Width - 0.5f, cardRect.Height - 0.5f), 14f, 14f, borderPaint);
        }
        canvas.Restore();

        var sampleY = (int)MathF.Round(20f + 30f * scale);
        var sampleX = (int)MathF.Ceiling(originX + 2f * scale);
        var baseline = ReadPixel(surface, sampleX, sampleY);

        // Frame 2: partial redraw clipped just inside the 1-DIP border (like SearchProgress + SearchQueryBox).
        var dirty = new SKRect(1f, 11f, 239f, 55f);
        canvas.Save();
        canvas.Scale(scale);
        canvas.Translate(originX / scale, 20f / scale);
        canvas.ClipRect(dirty);
        using (var scrimPaint = new SKPaint()) {
            scrimPaint.Color = scrim;
            canvas.DrawRect(dirty, scrimPaint);
        }
        BackdropBlur.RenderCard(canvas, cardRect, new CornerRadius(14), tint, dark, gpu: true);
        canvas.Restore();

        var firstInsideX = (int)MathF.Ceiling(originX + 1f * scale) + 1;
        var afterNearLeft = ReadPixel(surface, firstInsideX, sampleY);
        var afterSample = ReadPixel(surface, sampleX, sampleY);
        var afterMid = ReadPixel(surface, (int)MathF.Ceiling(originX + 60f * scale), sampleY);

        await Assert.That(Math.Abs(afterNearLeft.Red - baseline.Red)).IsLessThanOrEqualTo(2);
        await Assert.That(Math.Abs(afterSample.Red - baseline.Red)).IsLessThanOrEqualTo(2);
        await Assert.That(Math.Abs(afterMid.Red - baseline.Red)).IsLessThanOrEqualTo(2);
    }

    [Test]
    [Arguments(1.0f)]
    [Arguments(1.5f)]
    [Arguments(2.0f)]
    public async Task Caret_blink_partial_redraw_does_not_bleed_adjacent_text_into_card_glass(float scale) {
        using var surface = SKSurface.Create(new SKImageInfo(600, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        var scrim = new SKColor(0xFA, 0xF9, 0xFB, 0xFF);
        var textColor = new SKColor(0x13, 0x13, 0x16, 0xFF);
        var tint = new SKColor(0xFF, 0xFF, 0xFF, 194);
        var cardRect = new SKRect(0, 0, 240, 100);

        // Frame 1: full draw with dark glyph immediately to the left of the caret region.
        canvas.Clear(scrim);
        canvas.Save();
        canvas.Scale(scale);
        canvas.Translate(40f, 20f);
        BackdropBlur.RenderCard(canvas, cardRect, new CornerRadius(14), tint, dark: false, gpu: true);
        using (var textPaint = new SKPaint()) {
            textPaint.Color = textColor;
            canvas.DrawRect(new SKRect(50f, 16f, 80f, 36f), textPaint);
        }
        canvas.Restore();

        var caretX = (int)MathF.Round((40f + 81f) * scale);
        var caretY = (int)MathF.Round((20f + 26f) * scale);
        var baseline = ReadPixel(surface, caretX, caretY);

        // Frame 2: tiny caret dirty rect right next to the dark text block (x = 80..83).
        var caretDirty = new SKRect(80f, 14f, 83f, 38f);
        canvas.Save();
        canvas.Scale(scale);
        canvas.Translate(40f, 20f);
        canvas.ClipRect(caretDirty);
        using (var scrimPaint = new SKPaint()) {
            scrimPaint.Color = scrim;
            canvas.DrawRect(caretDirty, scrimPaint);
        }
        BackdropBlur.RenderCard(canvas, cardRect, new CornerRadius(14), tint, dark: false, gpu: true);
        canvas.Restore();

        var afterCaretRedraw = ReadPixel(surface, caretX, caretY);
        await Assert.That(Math.Abs(afterCaretRedraw.Red - baseline.Red)).IsLessThanOrEqualTo(2);
    }

    [Test]
    public async Task Full_redraw_blurs_backdrop_across_card() {
        using var surface = SKSurface.Create(new SKImageInfo(300, 160, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        var cardRect = new SKRect(0, 0, 200, 100);
        var tint = new SKColor(0xFF, 0xFF, 0xFF, 128);

        // High-contrast vertical split behind the card: black left half, white right half.
        canvas.Clear(SKColors.White);
        using (var darkPaint = new SKPaint()) {
            darkPaint.Color = SKColors.Black;
            canvas.DrawRect(new SKRect(0, 0, 140, 160), darkPaint);
        }

        canvas.Save();
        canvas.Translate(40f, 30f);
        BackdropBlur.RenderCard(canvas, cardRect, new CornerRadius(14), tint, dark: false, gpu: true);
        canvas.Restore();

        // Near the boundary (x = 140 in device coords), the blur blends black and white smoothly:
        // far left is darker than just right of the split, which is darker than far right.
        var farLeft = ReadPixel(surface, 60, 80);
        var nearSplitRight = ReadPixel(surface, 145, 80);
        var farRight = ReadPixel(surface, 220, 80);

        await Assert.That((int)farLeft.Red).IsLessThan(nearSplitRight.Red);
        await Assert.That((int)nearSplitRight.Red).IsLessThan(farRight.Red);
    }

    /// Text scrolled under a bar must not show through as grey where the bar's own text sits, and must be clear of
    /// the bar by its far edge.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(BackdropBlurKind.TopEdge)]
    [Arguments(BackdropBlurKind.BottomEdge)]
    public Task A_bar_hides_what_scrolls_under_it_and_fades_out_at_its_far_edge(BackdropBlurKind kind) => AvaloniaSession.RunOnUiAsync(async () => {
        using var appearance = new AppearanceScope();
        appearance.Apply(DesktopTheme.Light, DesktopLookAndFeel.Modern);
        var window = new Window {
            Width = 200, Height = 100,
            Content = new Panel { Background = Brushes.Black, Children = { new BackdropBlur { Kind = kind } } },
        };
        try {
            window.Show();
            AppearanceScope.Pump(window);
            using var frame = window.CaptureRenderedFrame()!;
            using var locked = frame.Lock();
            int Red(double along) {
                var y = (int)(locked.Size.Height * (kind == BackdropBlurKind.TopEdge ? along : 1 - along));
                // The pane is white and the text black, so every channel reads the same whatever the byte order.
                return Marshal.ReadByte(locked.Address, y * locked.RowBytes + locked.Size.Width / 2 * 4);
            }

            await Assert.That(Red(0.02)).IsGreaterThanOrEqualTo(240);
            await Assert.That(Red(0.4)).IsGreaterThanOrEqualTo(215);
            await Assert.That(Red(0.98)).IsLessThan(20);
        } finally { window.Close(); }
    });
}
