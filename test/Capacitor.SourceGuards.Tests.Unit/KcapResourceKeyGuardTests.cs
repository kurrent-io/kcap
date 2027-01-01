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

    // Resources set from code are keyed by a string literal.
    [GeneratedRegex(@"""(?<key>Kcap\w+)""")]
    private static partial Regex CodeDefinition();

    static IEnumerable<string> Keys(Regex pattern, string text) => pattern.Matches(text).Select(match => match.Groups["key"].Value);

    [Test]
    public async Task Every_kcap_resource_named_in_xaml_is_defined() {
        var app = Path.Combine(RepositoryRoot(), "src", "Capacitor.App");
        var sources = Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".axaml" or ".cs")
            .Where(path => !Path.GetRelativePath(app, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Select(path => (Path: path, Text: File.ReadAllText(path)))
            .ToList();
        var xaml = sources.Where(source => source.Path.EndsWith(".axaml", StringComparison.Ordinal)).ToList();
        var defined = xaml.SelectMany(source => Keys(XamlDefinition(), source.Text))
            .Concat(sources.Except(xaml).SelectMany(source => Keys(CodeDefinition(), source.Text)))
            .ToHashSet(StringComparer.Ordinal);
        var referenced = xaml.SelectMany(source => Keys(Reference(), source.Text).Select(key => (source.Path, Key: key))).ToList();

        await Assert.That(referenced).IsNotEmpty();
        await Assert.That(referenced.Where(use => !defined.Contains(use.Key))
            .Select(use => $"{Path.GetRelativePath(app, use.Path)}: {use.Key}").Distinct()).IsEmpty();
    }

    static string RepositoryRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
}
