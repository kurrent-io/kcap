using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Capacitor.SourceGuards.Tests.Unit;

/// <summary>
/// Avalonia's own ToggleSwitch reports itself to UI Automation as a button, so a Windows screen reader announces a
/// bare one as a plain button. Every switch in the desktop app is a <c>KcapToggleSwitch</c>, which reports a checkbox.
/// </summary>
public partial class AppToggleSwitchGuardTests {
    [GeneratedRegex(@"<ToggleSwitch[\s/>]")]
    private static partial Regex BareSwitch();

    [Test]
    [Arguments("<ToggleSwitch x:Name=\"A\" />")]
    [Arguments("<ToggleSwitch\n    Classes=\"kcapSwitch\" />")]
    [Arguments("<ToggleSwitch/>")]
    public async Task Pattern_flags_a_bare_switch(string xaml) =>
        await Assert.That(BareSwitch().IsMatch(xaml)).IsTrue();

    [Test]
    [Arguments("<views:KcapToggleSwitch x:Name=\"A\" />")]
    [Arguments("<Style Selector=\"ToggleSwitch.kcapSwitch\">")]
    [Arguments("<ToggleSwitch.Styles>")]
    public async Task Pattern_passes_the_app_switch_and_styles(string xaml) =>
        await Assert.That(BareSwitch().IsMatch(xaml)).IsFalse();

    [Test]
    public async Task No_app_view_uses_a_bare_toggle_switch() {
        var root = RepoRoot();

        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src", "Capacitor.App"), "*.axaml", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s is "bin" or "obj"))
            .Where(path => BareSwitch().IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToList();

        await Assert.That(offenders).IsEmpty()
            .Because("use <views:KcapToggleSwitch>, whose automation peer reports a checkbox");
    }

    static string RepoRoot([CallerFilePath] string here = "") {
        var dir = Path.GetDirectoryName(here);
        while (dir is not null && !File.Exists(Path.Combine(dir, "Capacitor.slnx")))
            dir = Path.GetDirectoryName(dir);

        return dir ?? throw new InvalidOperationException($"Could not locate repo root (Capacitor.slnx) walking up from {here}");
    }
}
