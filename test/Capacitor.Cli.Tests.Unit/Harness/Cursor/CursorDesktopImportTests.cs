using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Tests.Unit.Harness.Cursor;

/// <summary>Sessions Grok Build's desktop app wrote, as <c>kcap import</c> finds them.</summary>
public class CursorDesktopImportTests {
    const string Dashed   = "2866d254-1111-4222-8333-944455556666";
    const string Session  = "2866d254111142228333944455556666";
    const string Project  = "Users-me-my-repo";
    const string Line     = """{"role":"user","message":{"content":[{"type":"text","text":"hello"}]}}""" + "\n";

    [TempHome] public required TempHome Home { get; init; }

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    string FileDesktop(string content = Line) =>
        Home.CreateFile([".grok", "agent-host-daemon", "projects", Project, "agent-transcripts", Dashed, $"{Dashed}.jsonl"], content);

    string FileCursor(string content = Line) =>
        Home.CreateFile([".cursor", "projects", Project, "agent-transcripts", Dashed, $"{Dashed}.jsonl"], content);

    void FileMeta() => Home.CreateFile([".grok", "agent-host-daemon", "sessions", Dashed, "meta.json"],
        """{"createdAtMs":1797439858006,"workspacePaths":["/Users/me/my.repo"]}""");

    async Task<List<DiscoveredSession>> DiscoverAsync(DiscoveryFilters? filters = null) {
        var found = new List<DiscoveredSession>();
        foreach (var source in SetupCommand.BuildImportSources(Config.Root, TestHarnesses.Under(Home), new GitProviderRouter(), TimeProvider.System, vendors: [HarnessId.Cursor]))
            if (source.IsAvailable) found.AddRange(await source.DiscoverAsync(filters ?? new DiscoveryFilters(null, null, null, 0), CancellationToken.None));

        return found;
    }

    [Test]
    public async Task A_desktop_session_is_found_with_the_workspace_and_start_the_app_recorded() {
        var path = FileDesktop();
        FileMeta();

        var found = (await DiscoverAsync()).Single();

        await Assert.That(found.SessionId).IsEqualTo(Session);
        await Assert.That(found.Vendor).IsEqualTo(HarnessId.Cursor);
        await Assert.That(found.SourceMeta["TranscriptPath"]).IsEqualTo(path);
        await Assert.That(found.Cwd).IsEqualTo("/Users/me/my.repo");
        await Assert.That(found.SourceMeta["WorkspaceFolder"]).IsEqualTo("/Users/me/my.repo");
        await Assert.That(found.FirstTimestamp).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1797439858006));
    }

    [Test]
    [Arguments("/Users/me/my.repo", 1)]
    [Arguments("/Users/me/other", 0)]
    public async Task A_folder_filter_goes_by_the_workspace_the_app_recorded(string cwd, int expected) {
        FileDesktop();
        FileMeta();

        await Assert.That((await DiscoverAsync(new DiscoveryFilters(cwd, null, null, 0))).Count).IsEqualTo(expected);
    }

    [Test]
    public async Task A_desktop_session_with_no_record_is_still_found() {
        FileDesktop();

        await Assert.That((await DiscoverAsync()).Single().Cwd).IsNull();
    }

    /// <summary>The app copies older sessions into its own directory, and either copy can be carried on from.</summary>
    [Test]
    [Arguments(1, 1, false)]
    [Arguments(1, 2, false)]
    [Arguments(2, 1, true)]
    public async Task Of_two_copies_the_one_that_was_carried_on_comes_first(int desktopLines, int cursorLines, bool desktopWins) {
        var desktop = FileDesktop(string.Concat(Enumerable.Repeat(Line, desktopLines)));
        var cursor  = FileCursor(string.Concat(Enumerable.Repeat(Line, cursorLines)));

        // Import keeps the first copy of a session its sources give it.
        await Assert.That((await DiscoverAsync())[0].SourceMeta["TranscriptPath"]).IsEqualTo(desktopWins ? desktop : cursor);
    }
}
