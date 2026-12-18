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

        await Assert.That(Path.GetDirectoryName(paths.SpawnHook)).IsEqualTo(Path.GetDirectoryName(Path.Combine("/h/.kiro", "hooks", "x")));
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

    /// <summary>Crew reads hooks from its <c>agent.kiro_hooks_dir</c> setting when that resolves strictly inside the
    /// user's home, and from <c>~/.kiro/hooks</c> otherwise, so kcap installs its hook in the same folder.</summary>
    [Test]
    [Arguments(null, ".kiro/hooks")]
    [Arguments("~/my-hooks", "my-hooks")]
    [Arguments("{home}/nested/hooks", "nested/hooks")]
    [Arguments("~", ".kiro/hooks")]
    [Arguments("/elsewhere/hooks", ".kiro/hooks")]
    [Arguments("relative/hooks", ".kiro/hooks")]
    [Arguments("", ".kiro/hooks")]
    [Arguments("~/bad\0hooks", ".kiro/hooks")]
    public async Task Hooks_folder_is_the_one_crew_reads(string? setting, string expected) {
        using var home = new TempDir();
        var       kiro = home.CreateDir(".kiro").Path;
        var agent = setting is null ? "{}" : System.Text.Json.JsonSerializer.Serialize(new { kiro_hooks_dir = setting.Replace("{home}", home.Path) });
        home.CreateFile([".kiro", "crew", "config.json"], $$"""{"agent":{{agent}}}""");

        await Assert.That(new KiroCrewPaths(kiro, null).HooksDir).IsEqualTo(Path.GetFullPath(Path.Combine(home.Path, expected)));
    }

    /// <summary>The setting lives in Crew's own root, which <c>KIROCREW_HOME</c> moves; a config Crew cannot parse is no setting.</summary>
    [Test]
    public async Task Hooks_setting_is_read_from_crews_root() {
        using var home = new TempDir();
        var       kiro = home.CreateDir(".kiro").Path;
        home.CreateFile(["moved", "config.json"], """{"agent":{"kiro_hooks_dir":"~/moved-hooks"}}""");
        home.CreateFile([".kiro", "crew", "config.json"], "{ not json");

        await Assert.That(new KiroCrewPaths(kiro, home.PathTo("moved")).HooksDir).IsEqualTo(Path.Combine(home.Path, "moved-hooks"));
        await Assert.That(new KiroCrewPaths(kiro, null).HooksDir).IsEqualTo(Path.Combine(kiro, "hooks"));
    }

    /// <summary>Crew judges the folder a link reaches, so a link out of the home is no setting, and one that stays inside
    /// it is honoured.</summary>
    [Test]
    public async Task A_linked_hooks_folder_counts_where_it_leads() {
        if (OperatingSystem.IsWindows()) return;
        using var home    = new TempDir();
        using var outside = new TempDir();
        var       kiro    = home.CreateDir(".kiro").Path;
        Directory.CreateSymbolicLink(home.PathTo("out"), outside.Path);
        Directory.CreateSymbolicLink(home.PathTo("in"), home.CreateDir("real").Path);

        home.CreateFile([".kiro", "crew", "config.json"], """{"agent":{"kiro_hooks_dir":"~/out/hooks"}}""");
        await Assert.That(new KiroCrewPaths(kiro, null).HooksDir).IsEqualTo(Path.Combine(kiro, "hooks"));

        File.WriteAllText(home.PathTo(".kiro", "crew", "config.json"), """{"agent":{"kiro_hooks_dir":"~/in/hooks"}}""");
        await Assert.That(new KiroCrewPaths(kiro, null).HooksDir).IsEqualTo(Path.Combine(home.Path, "in", "hooks"));
    }
}
