using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Capacitor.SourceGuards.Tests.Unit;

/// <summary>
/// The desktop app draws its keyboard focus ring only after a key press. Two shapes put it up after a click: code that
/// moves focus naming <c>NavigationMethod.Tab</c> or <c>Directional</c> itself, from a handler a click can reach, and a
/// style that draws a focus rim on plain <c>:focus</c> or <c>:focus-within</c>, which a click sets too. Code takes its
/// method from <c>InputModality.Method()</c>; a style keys on <c>:focus-visible</c> or the <c>focusVisibleWithin</c>
/// class, and only a text field, which shows focus however it got it, keys on plain focus.
/// </summary>
public partial class KeyboardFocusRingGuardTests {
    // A keyboard method is fine where it is compared with a reported one, or handed to InputModality.
    [GeneratedRegex(@"NavigationMethod\.(?:Tab|Directional)\b")]
    private static partial Regex KeyboardMethod();

    [GeneratedRegex(@"(?:InputModality\.Method\(\s*|[=!]=\s*|\bis\s+(?:not\s+)?\(?\s*|\bor\s+|\bcase\s+)$")]
    private static partial Regex ReadsOrAsks();

    [GeneratedRegex(@"<Style\s+Selector=""(?<selector>[^""]*)""[^>]*>(?<body>.*?)</Style>", RegexOptions.Singleline)]
    private static partial Regex StyleBlock();

    [GeneratedRegex(@"\bKcap\w*Focus\w*")]
    private static partial Regex FocusResource();

    [GeneratedRegex(@"(?<![\w|-])(?<type>[A-Za-z][\w|]*)?(?:[.#][\w-]+|:[\w-]+(?:\([^()]*\))?)*:focus(?<within>-within)?(?![\w-])")]
    private static partial Regex PlainFocus();

    static readonly string[] TextTypes = ["TextBox"];
    static readonly string[] TextHosts = ["TextBox", "NumericUpDown"];

    static IEnumerable<string> MovedWithKeyboardMethod(string code) {
        var text = SourceCode.WithoutCommentsOrStrings(code);
        foreach (Match match in KeyboardMethod().Matches(text)) {
            var before = text[Math.Max(0, match.Index - 40)..match.Index];
            if (!ReadsOrAsks().IsMatch(before)) yield return text[Math.Max(0, match.Index - 30)..(match.Index + match.Length)].Trim();
        }
    }

    static IEnumerable<string> RingOnPlainFocus(string xaml) {
        foreach (Match style in StyleBlock().Matches(xaml)) {
            if (!FocusResource().IsMatch(style.Groups["body"].Value)) continue;
            foreach (Match focus in PlainFocus().Matches(style.Groups["selector"].Value)) {
                var allowed = focus.Groups["within"].Success ? TextHosts : TextTypes;
                if (!allowed.Contains(focus.Groups["type"].Value)) yield return focus.Value;
            }
        }
    }

    [Test]
    [Arguments("button.Focus(NavigationMethod.Tab);")]
    [Arguments("row.Focus(NavigationMethod.Directional);")]
    [Arguments("var method = byKey ? NavigationMethod.Tab : NavigationMethod.Unspecified;")]
    [Arguments("static Control? First(Control c, NavigationMethod method = NavigationMethod.Directional) => null;")]
    public async Task Pattern_flags_code_that_names_a_keyboard_method(string code) =>
        await Assert.That(MovedWithKeyboardMethod(code)).IsNotEmpty();

    [Test]
    [Arguments("button.Focus(InputModality.Method());")]
    [Arguments("row.Focus(InputModality.Method(NavigationMethod.Directional));")]
    [Arguments("if (e.NavigationMethod != NavigationMethod.Tab) return;")]
    [Arguments("var keyed = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;")]
    [Arguments("if (e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) return;")]
    [Arguments("switch (m) { case NavigationMethod.Tab or NavigationMethod.Directional: break; }")]
    [Arguments("// row.Focus(NavigationMethod.Tab);")]
    public async Task Pattern_passes_code_that_asks_or_compares(string code) =>
        await Assert.That(MovedWithKeyboardMethod(code)).IsEmpty();

    [Test]
    [Arguments("""<Style Selector="Button.chip:focus"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    [Arguments("""<Style Selector="ComboBox.kcapField:focus /template/ Border#Background"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    [Arguments("""<Style Selector="Border.card:not(.dragOver):focus-within"><Setter Property="BoxShadow" Value="{DynamicResource KcapModernComposerFocusShadow}" /></Style>""")]
    [Arguments("""<Style Selector="TextBox.a:focus,&#10; Border.b:focus-within"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    public async Task Pattern_flags_a_focus_rim_on_plain_focus(string xaml) =>
        await Assert.That(RingOnPlainFocus(xaml)).IsNotEmpty();

    [Test]
    [Arguments("""<Style Selector="Button.chip:focus-visible"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    [Arguments("""<Style Selector="Border.card.focusVisibleWithin"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    [Arguments("""<Style Selector=":is(TopLevel).modernGlass TextBox.kcapField:focus /template/ Border#PART_BorderElement"><Setter Property="BoxShadow" Value="{DynamicResource KcapModernFieldFocusShadow}" /></Style>""")]
    [Arguments("""<Style Selector="NumericUpDown.kcapField /template/ TextBox#PART_TextBox:focus /template/ Border#PART_BorderElement"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    [Arguments("""<Style Selector="NumericUpDown.kcapField:focus-within"><Setter Property="BorderBrush" Value="{StaticResource KcapFocusRimBrush}" /></Style>""")]
    [Arguments("""<Style Selector="ComboBox.kcapField:focus /template/ Border#Background"><Setter Property="BorderBrush" Value="{StaticResource KcapFieldBorderBrush}" /></Style>""")]
    public async Task Pattern_passes_keyboard_keyed_rims_and_text_fields(string xaml) =>
        await Assert.That(RingOnPlainFocus(xaml)).IsEmpty();

    [Test]
    public async Task No_desktop_code_moves_focus_with_a_keyboard_method_of_its_own() {
        var root = RepoRoot();
        var offenders = AppFiles(root, "*.cs")
            .Where(path => Path.GetFileName(path) != "InputModality.cs")
            .SelectMany(path => MovedWithKeyboardMethod(File.ReadAllText(path)).Select(hit => $"{Path.GetRelativePath(root, path).Replace('\\', '/')}: {hit}"))
            .ToList();

        await Assert.That(offenders).IsEmpty()
            .Because("take the method from InputModality.Method(), so focus moved after a click shows no keyboard ring");
    }

    [Test]
    public async Task No_desktop_style_draws_a_focus_rim_on_a_click() {
        var root = RepoRoot();
        var offenders = AppFiles(root, "*.axaml")
            .SelectMany(path => RingOnPlainFocus(File.ReadAllText(path)).Select(hit => $"{Path.GetRelativePath(root, path).Replace('\\', '/')}: {hit}"))
            .ToList();

        await Assert.That(offenders).IsEmpty()
            .Because("key a focus rim on :focus-visible, or on the focusVisibleWithin class for a container; a click sets :focus and :focus-within");
    }

    static IEnumerable<string> AppFiles(string root, string pattern) =>
        Directory.EnumerateFiles(Path.Combine(root, "src", "Capacitor.App"), pattern, SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s is "bin" or "obj"));

    static string RepoRoot([CallerFilePath] string here = "") {
        var dir = Path.GetDirectoryName(here);
        while (dir is not null && !File.Exists(Path.Combine(dir, "Capacitor.slnx")))
            dir = Path.GetDirectoryName(dir);

        return dir ?? throw new InvalidOperationException($"Could not locate repo root (Capacitor.slnx) walking up from {here}");
    }
}
