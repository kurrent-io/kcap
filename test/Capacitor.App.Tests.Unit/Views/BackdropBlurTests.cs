using Avalonia;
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

    /// The header glass sits flush with the island's top edge; the desk above it must not haze into the glass.
    [Test]
    [Arguments(true, 1.0f)]
    [Arguments(true, 2.0f)]
    [Arguments(false, 1.0f)]
    [Arguments(false, 2.0f)]
    public async Task Edge_glass_does_not_pull_in_what_lies_beyond_its_bounds(bool top, float scale) {
        using var surface = SKSurface.Create(new SKImageInfo(600, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        var desk = new SKColor(0x70, 0x6C, 0x7A, 0xFF);
        var tint = new SKColor(0xFF, 0xFF, 0xFF, 163);
        var edgeRect = new SKRect(0, 0, 200, 80);

        canvas.Clear(desk);
        canvas.Save();
        canvas.Scale(scale);
        canvas.Translate(10f, 50f);
        using (var island = new SKPaint()) {
            island.Color = SKColors.White;
            canvas.DrawRect(edgeRect, island);
        }
        BackdropBlur.RenderEdge(canvas, edgeRect, tint, top, gpu: true);
        canvas.Restore();

        var nearEdgeY = (int)MathF.Round((50f + (top ? 2f : 78f)) * scale);
        var pixel = ReadPixel(surface, (int)MathF.Round(110f * scale), nearEdgeY);
        await Assert.That((int)pixel.Red).IsGreaterThanOrEqualTo(253);
    }

    /// A pulsing mark repaints a small patch. Blurring only that patch gives different glass from blurring
    /// the whole bar, so the patch shows as a box; repainting the whole bar gives the same glass back.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Repainting_a_patch_of_header_glass_differs_from_the_glass_around_it_and_a_full_repaint_does_not(bool dark) {
        using var surface = SKSurface.Create(new SKImageInfo(800, 200, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Scale(2);
        var header = new SKRect(0, 0, 400, 100);
        var paper = dark ? new SKColor(0x20, 0x21, 0x23) : SKColors.White;
        var ink = dark ? new SKColor(0xE2, 0xE2, 0xE0) : new SKColor(0x13, 0x13, 0x16);
        var tint = paper.WithAlpha(dark ? (byte)214 : (byte)163);

        void Paint(SKRect dirty) {
            canvas.Save();
            canvas.ClipRect(dirty);
            canvas.Clear(paper);
            using var text = new SKPaint();
            text.Color = ink;
            for (var y = 6; y < 100; y += 24) canvas.DrawRect(new SKRect(20, y, 200, y + 12), text);
            BackdropBlur.RenderEdge(canvas, header, tint, top: true, gpu: true);
            canvas.Restore();
        }

        Paint(header);
        var settled = ReadPixel(surface, 60, 64);
        Paint(new SKRect(24, 30, 36, 42));
        var patched = ReadPixel(surface, 60, 64);
        Paint(header);
        var repainted = ReadPixel(surface, 60, 64);

        await Assert.That(Math.Abs(patched.Red - settled.Red)).IsGreaterThan(4);
        await Assert.That(repainted).IsEqualTo(settled);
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
}
