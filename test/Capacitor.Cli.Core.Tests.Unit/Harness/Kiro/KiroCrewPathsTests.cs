using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

public class KiroCrewPathsTests {
    [Test]
    public async Task Crew_root_defaults_under_the_kiro_root_and_honours_its_override() {
        await Assert.That(new KiroCrewPaths("/h/.kiro", null).Root).IsEqualTo(Path.Combine("/h/.kiro", "crew"));
        await Assert.That(new KiroCrewPaths("/h/.kiro", "/custom/crew").Root).IsEqualTo("/custom/crew");
    }

    /// <summary>Crew reads hooks from <c>~/.kiro/hooks</c> even when its own root is moved.</summary>
    [Test]
    public async Task Hook_stays_under_the_kiro_root_when_the_crew_root_moves() {
        var paths = new KiroCrewPaths("/h/.kiro", "/custom/crew");

        await Assert.That(Path.GetDirectoryName(paths.SpawnHook)).IsEqualTo(Path.Combine("/h/.kiro", "hooks"));
        await Assert.That(paths.SkillsDir).IsEqualTo(Path.Combine("/custom/crew", "skills"));
    }

    [Test]
    public async Task A_harness_over_an_isolated_kiro_root_keeps_crew_inside_it() {
        var harness = KiroHarness.Over(new KiroPaths(new("/iso"), null));

        await Assert.That(harness.Crew.Root).IsEqualTo(Path.Combine(harness.Paths.ConfigRoot, "crew"));
    }

    /// <summary>An installed Crew that has never run has no <c>~/.kiro/crew</c>, so only its app folder shows it:
    /// <c>KiroCrew.app</c> on macOS, <c>%LOCALAPPDATA%\Programs\KiroCrew</c> on Windows.</summary>
    [Test]
    [Arguments("KiroCrew.app")]
    [Arguments("KiroCrew")]
    public async Task An_installed_crew_app_that_has_not_run_is_crew(string app) {
        using var apps = new TempDir();
        apps.CreateDir(app);
        var harness = KiroHarness.Over(new KiroPaths(new(apps.PathTo("home")), null));

        await Assert.That(harness.HasCrew(DesktopAppProbe.Searching(apps.Path))).IsTrue();
        await Assert.That(harness.HasCrew(DesktopAppProbe.None)).IsFalse();
    }
}
