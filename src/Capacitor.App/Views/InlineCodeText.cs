using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Capacitor.App.Views;

/// Renders app copy that names a command in backticks, such as "Retry with `kcap agent resume`", as a
/// TextBlock's inlines: the command in the mono face and full text colour, the backticks dropped. The
/// accessible name carries the same words, so a screen reader never reads the backticks either.
public static class InlineCodeText {
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>("Text", typeof(InlineCodeText));

    static InlineCodeText() => TextProperty.Changed.AddClassHandler<TextBlock>((block, _) => Render(block));

    public static string? GetText(TextBlock block) => block.GetValue(TextProperty);

    public static void SetText(TextBlock block, string? value) => block.SetValue(TextProperty, value);

    /// Even pieces are prose and odd ones code; an unpaired backtick leaves the rest as prose.
    internal static IReadOnlyList<(string Text, bool IsCode)> Split(string text) {
        var pieces = text.Split('`');
        if (pieces.Length % 2 == 0) pieces = [.. pieces[..^2], pieces[^2] + "`" + pieces[^1]];
        return pieces.Select((piece, i) => (piece, i % 2 == 1)).Where(p => p.piece.Length > 0).ToArray();
    }

    static void Render(TextBlock block) {
        var text = GetText(block) ?? "";
        var pieces = Split(text);
        var inlines = new InlineCollection();
        foreach (var (piece, isCode) in pieces) {
            var run = new Run(piece);
            if (isCode) {
                if (Find(block, "KcapFontFamilyMono") is FontFamily mono) run.FontFamily = mono;
                if (Find(block, "KcapTextBrush") is IBrush brush) run.Foreground = brush;
            }
            inlines.Add(run);
        }
        block.Inlines = inlines;
        AutomationProperties.SetName(block, string.Concat(pieces.Select(p => p.Text)));
    }

    static object? Find(TextBlock block, string key) =>
        block.TryFindResource(key, out var found) || Application.Current?.TryFindResource(key, out found) == true ? found : null;
}
