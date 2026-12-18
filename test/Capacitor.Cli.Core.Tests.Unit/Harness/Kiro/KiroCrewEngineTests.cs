using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

public class KiroCrewEngineTests {
    const string Downloaded = "kiro/crew/engines/kas";

    [TempDir] public required TempDir Tmp { get; init; }

    KiroCrewEngine? Find() => KiroCrewEngine.Find(new(Tmp.PathTo("kiro"), null), DesktopAppProbe.Searching(Tmp.PathTo("apps")));

    [Test]
    [Arguments("apps/KiroCrew.app/Contents/Resources/backend-dist/kas")]
    [Arguments("apps/KiroCrew/resources/backend-dist/kas")]
    [Arguments(Downloaded)]
    [Arguments("kiro/crew-venv/lib/python3.12/site-packages/kiro_crew/_kas_engine")]
    [Arguments("kiro/crew-venv-current/lib/python3.13/site-packages/kiro_crew/_kas_engine")]
    public async Task Every_place_crew_keeps_an_engine_is_searched(string root) {
        root = root.Replace('/', Path.DirectorySeparatorChar);
        Tmp.CreateFile(Path.Combine(root, "BUNDLED-VERSION"), "0.66.127-node22.23.4");
        var folder = KiroCrewEngineTree.Create(Tmp, root, "0.66.127-node22.23.4");

        await Assert.That(Find()).IsEqualTo(
            new KiroCrewEngine("0.66.127-node22.23.4", folder, KiroCrewEngineTree.NodePath(folder), KiroCrewEngineTree.ServerPath(folder)));
    }

    /// <summary>Crew leaves older engines behind when it updates, and orders versions by number, not by text.</summary>
    [Test]
    public async Task The_newest_engine_wins_wherever_it_is() {
        KiroCrewEngineTree.Create(Tmp, "apps/KiroCrew.app/Contents/Resources/backend-dist/kas", "0.66.9-node22.23.4");
        KiroCrewEngineTree.Create(Tmp, Downloaded, "0.66.127-node22.23.4");
        KiroCrewEngineTree.Create(Tmp, Downloaded, "0.65.200-node24.1.0");

        await Assert.That(Find()?.Version).IsEqualTo("0.66.127-node22.23.4");
    }

    public static IEnumerable<string> UnusableManifests() => [
        "not json",
        "[]",
        """{"version":"9.0.0"}""",
        KiroCrewEngineTree.InstallJson("9.0.0", "../0.66.127/" + KiroCrewEngineTree.NodeEntry, KiroCrewEngineTree.ServerEntry),
        KiroCrewEngineTree.InstallJson("9.0.0", KiroCrewEngineTree.NodeEntry, "../0.66.127/" + KiroCrewEngineTree.ServerEntry),
        KiroCrewEngineTree.InstallJson("9.0.0", "/bin/sh", KiroCrewEngineTree.ServerEntry),
        KiroCrewEngineTree.InstallJson("9.0.0", KiroCrewEngineTree.NodeEntry, "missing.js"),
        KiroCrewEngineTree.InstallJson("9.0.0", "missing", KiroCrewEngineTree.ServerEntry),
        KiroCrewEngineTree.InstallJson("9.0.0", "a\\u0000b", KiroCrewEngineTree.ServerEntry),
    ];

    [Test]
    [MethodDataSource(nameof(UnusableManifests))]
    public async Task An_engine_whose_manifest_cannot_be_used_is_passed_over(string installJson) {
        KiroCrewEngineTree.Create(Tmp, Downloaded, "9.0.0", installJson);
        KiroCrewEngineTree.Create(Tmp, Downloaded, "0.66.127");

        await Assert.That(Find()?.Version).IsEqualTo("0.66.127");
    }

    [Test]
    public async Task An_engine_crew_is_still_unpacking_is_not_run() {
        KiroCrewEngineTree.Create(Tmp, Downloaded, ".staging-9.0.0");

        await Assert.That(Find()).IsNull();
    }
}
