using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Capacitor.SourceGuards.Tests.Unit;

/// <summary>
/// Only a build carrying the KcapReleaseBuild stamp sends telemetry by default, so a stamp that stops reaching a release
/// build makes every install silent with every other test green. Pins the chain: release.yml asks for a release, each
/// publish passes that on, and Directory.Build.props turns it into the metadata TelemetryEnvironment reads.
/// </summary>
public partial class ReleaseStampGuardTests {
    [GeneratedRegex(@"dotnet publish [^\n]*\n[^\n]*-p:KcapReleaseBuild=\$\{\{ inputs\.release \}\}")]
    private static partial Regex StampedPublish();

    [GeneratedRegex("dotnet publish ")]
    private static partial Regex Publish();

    [GeneratedRegex(@"uses: \./\.github/workflows/(?:cli-build|desktop)\.yml\n")]
    private static partial Regex BuildCall();

    [GeneratedRegex(@"uses: \./\.github/workflows/(?:cli-build|desktop)\.yml\n(?:    [^\n]*\n)*?      release: true\n")]
    private static partial Regex ReleaseCall();

    [Test]
    public async Task Directory_build_props_stamps_a_release_build() {
        var props = File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props"));

        await Assert.That(props).Contains("""<ItemGroup Condition="'$(KcapReleaseBuild)' == 'true'">""");
        await Assert.That(props).Contains("""<AssemblyMetadata Include="KcapReleaseBuild" Value="true" />""");
    }

    [Test]
    [Arguments("cli-build.yml")]
    [Arguments("desktop.yml")]
    public async Task Every_publish_passes_the_release_input_on(string workflow) {
        var yaml = Workflow(workflow);
        var publishes = Publish().Count(yaml);

        await Assert.That(publishes).IsGreaterThan(0);
        await Assert.That(StampedPublish().Count(yaml)).IsEqualTo(publishes);
    }

    [Test]
    public async Task The_release_workflow_builds_every_artifact_as_a_release() {
        var yaml = Workflow("release.yml");
        var calls = BuildCall().Count(yaml);

        await Assert.That(calls).IsGreaterThan(0);
        await Assert.That(ReleaseCall().Count(yaml)).IsEqualTo(calls);
    }

    static string Workflow(string name) =>
        File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", name)).ReplaceLineEndings("\n");

    static string RepoRoot([CallerFilePath] string here = "") {
        var dir = Path.GetDirectoryName(here);
        while (dir is not null && !File.Exists(Path.Combine(dir, "Capacitor.slnx")))
            dir = Path.GetDirectoryName(dir);

        return dir ?? throw new InvalidOperationException($"Could not locate repo root (Capacitor.slnx) walking up from {here}");
    }
}
