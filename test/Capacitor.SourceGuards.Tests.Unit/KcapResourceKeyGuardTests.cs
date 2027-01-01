using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Capacitor.SourceGuards.Tests.Unit;

/// <summary>
/// Every <c>Kcap*</c> resource the desktop app's XAML names is defined somewhere in the app. A <c>DynamicResource</c>
/// with no definition is silent: the property falls back to its default, so a brush paints nothing and the control
/// stops taking clicks there.
/// </summary>
public partial class KcapResourceKeyGuardTests {
    [GeneratedRegex(@"\{(?:Dynamic|Static)Resource\s+(?:ResourceKey=)?(?<key>Kcap\w+)")]
    private static partial Regex Reference();

    [GeneratedRegex(@"x:Key=""(?<key>Kcap\w+)""")]
    private static partial Regex XamlDefinition();

    // Set from code, in DesktopReadingResources and DesktopScrollbarPreference. Listed by hand because a key in C# may as
    // well be a lookup, which defines nothing.
    static readonly string[] SetFromCode = ["KcapReadingFamily", "KcapUseMonospaceReading", "KcapTranscriptAutoHideScrollbar"];

    static IEnumerable<string> Keys(Regex pattern, string text) => pattern.Matches(text).Select(match => match.Groups["key"].Value);

    [Test]
    public async Task Every_kcap_resource_named_in_xaml_is_defined() {
        var app = Path.Combine(RepositoryRoot(), "src", "Capacitor.App");
        var xaml = Directory.EnumerateFiles(app, "*.axaml", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(app, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(path => (Path: path, Text: File.ReadAllText(path)))
            .ToList();
        var defined = xaml.SelectMany(source => Keys(XamlDefinition(), source.Text)).Concat(SetFromCode).ToHashSet(StringComparer.Ordinal);
        var referenced = xaml.SelectMany(source => Keys(Reference(), source.Text).Select(key => (source.Path, Key: key))).ToList();

        await Assert.That(referenced).IsNotEmpty();
        await Assert.That(referenced.Where(use => !defined.Contains(use.Key))
            .Select(use => $"{Path.GetRelativePath(app, use.Path)}: {use.Key}").Distinct()).IsEmpty();
    }

    static string RepositoryRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
}
