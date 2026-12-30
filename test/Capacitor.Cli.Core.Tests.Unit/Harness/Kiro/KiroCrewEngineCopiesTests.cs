using Capacitor.Cli.Core.Harness.Kiro;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

public class KiroCrewEngineCopiesTests {
    [TempDir] public required TempDir Tmp { get; init; }

    string Root => Tmp.PathTo("copies");

    KiroCrewEngine Crew(string version) => KiroCrewEngine.Read(KiroCrewEngineTree.Create(Tmp, "crew", version))!;

    [Test]
    public async Task A_copy_is_complete_and_outlives_crews_own_folder() {
        var crew = Crew("1.0.0");
        var copy = new KiroCrewEngineCopies(Root).GetOrCreate(crew);

        Directory.Delete(crew.Folder, recursive: true);

        await Assert.That(copy.Folder).IsEqualTo(Path.Combine(Root, "1.0.0"));
        await Assert.That(KiroCrewEngine.Read(copy.Folder)).IsEqualTo(copy);
    }

    [Test]
    public async Task A_version_is_copied_once() {
        var crew   = Crew("1.0.0");
        var copies = new KiroCrewEngineCopies(Root);
        var marker = Path.Combine(copies.GetOrCreate(crew).Folder, "marker");
        await File.WriteAllTextAsync(marker, "");

        copies.GetOrCreate(crew);

        await Assert.That(File.Exists(marker)).IsTrue();
    }

    /// <summary>A daemon killed while copying leaves part of an engine.</summary>
    [Test]
    public async Task Part_of_a_copy_is_replaced() {
        Tmp.CreateFile(Path.Combine("copies", "1.0.0", "install.json"), "{");

        var copy = new KiroCrewEngineCopies(Root).GetOrCreate(Crew("1.0.0"));

        await Assert.That(KiroCrewEngine.Read(Path.Combine(Root, "1.0.0"))).IsEqualTo(copy);
    }

    /// <summary>Every launch on a full disk tries again, and must not fill it further.</summary>
    [Test]
    public async Task A_copy_that_fails_leaves_nothing_behind() {
        Skip.Unless(!OperatingSystem.IsWindows(), "The unreadable file is made with Unix permissions.");

        var crew = Crew("1.0.0");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(crew.ServerPath, UnixFileMode.None);

        await Assert.That(() => new KiroCrewEngineCopies(Root).GetOrCreate(crew)).Throws<UnauthorizedAccessException>();
        await Assert.That(Directory.GetDirectories(Root)).IsEmpty();
    }

    [Test]
    public async Task Only_the_version_crew_has_now_is_kept() {
        var copies = new KiroCrewEngineCopies(Root);
        copies.GetOrCreate(Crew("1.0.0"));
        Tmp.CreateFile(Path.Combine("copies", ".partial-1", "bundle", "a.js"));

        copies.GetOrCreate(Crew("2.0.0"));

        await Assert.That(Directory.GetDirectories(Root).Select(folder => Path.GetFileName(folder))).IsEquivalentTo(["2.0.0"]);
    }

    /// <summary>An agent started before Crew's update still loads scripts from the older copy.</summary>
    [Test]
    public async Task A_copy_an_agent_runs_from_is_kept_whole() {
        Skip.Unless(OperatingSystem.IsWindows(), "Only Windows refuses to delete a program that is running, and only Windows needs copies.");

        var copies = new KiroCrewEngineCopies(Root);
        var old    = copies.GetOrCreate(Crew("1.0.0"));

        await using (File.Open(old.NodePath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            copies.GetOrCreate(Crew("2.0.0"));
            await Assert.That(KiroCrewEngine.Read(old.Folder)).IsEqualTo(old);
        }

        copies.GetOrCreate(Crew("2.0.0"));
        await Assert.That(Directory.Exists(old.Folder)).IsFalse();
    }
}
