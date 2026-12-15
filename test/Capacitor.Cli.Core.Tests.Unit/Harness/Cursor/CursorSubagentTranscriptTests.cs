using Capacitor.Cli.Core.Harness.Cursor;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Cursor;

public class CursorSubagentTranscriptTests {
    const string Parent = "2866d254-1111-4222-8333-944455556666";
    const string Child  = "f86b6e1d-aaaa-4bbb-8ccc-dddddddddddd";

    static string PathOf(params string[] segments) =>
        Path.Combine([Path.DirectorySeparatorChar + "home", ".cursor", "projects", "ws", .. segments]);

    public static IEnumerable<Func<(string Path, string? Parent)>> Layouts() {
        yield return () => (PathOf("agent-transcripts", Parent, "subagents", $"{Child}.jsonl"), Parent);
        yield return () => (PathOf("agent-transcripts", Child, $"{Child}.jsonl"), null);
        yield return () => (PathOf("agent-transcripts", Parent, "subagents", $"{Parent}.jsonl"), null);
        yield return () => (PathOf("agent-transcripts", Parent, "subagents", "0000-other.jsonl"), null);
        yield return () => (PathOf("elsewhere", Parent, "subagents", $"{Child}.jsonl"), null);
        yield return () => (PathOf("agent-transcripts", Child, "subagents", $"{Child}.jsonl"), null);
    }

    /// <summary>Only a transcript filed under another session's <c>subagents</c> folder in Cursor's transcript tree names
    /// a parent.</summary>
    [Test]
    [MethodDataSource(nameof(Layouts))]
    public async Task A_subagent_transcript_names_the_session_it_sits_under((string Path, string? Parent) layout) =>
        await Assert.That(CursorSubagentTranscript.ParentOf(layout.Path, Child)).IsEqualTo(layout.Parent);

    [Test]
    public async Task A_transcript_naming_another_session_names_no_parent() =>
        await Assert.That(CursorSubagentTranscript.ParentOf(PathOf("agent-transcripts", Parent, "subagents", $"{Child}.jsonl"), Parent)).IsNull();

    [TempDir] public required TempDir Projects { get; init; }

    /// <summary>A subagent's transcript is found under whichever project holds it, whatever form its id takes, and
    /// a session's own top-level transcript is not mistaken for one.</summary>
    [Test]
    [Arguments(Child)]
    [Arguments("f86b6e1daaaa4bbb8cccdddddddddddd")]
    public async Task A_subagent_transcript_is_found_under_any_project(string sessionId) {
        Projects.CreateFile(["ws-one", "agent-transcripts", Child, $"{Child}.jsonl"]);
        var expected = Projects.CreateFile(["ws-two", "agent-transcripts", Parent, "subagents", $"{Child}.jsonl"]);
        Projects.CreateDir("empty-window");

        await Assert.That(CursorSubagentTranscript.Find(Projects.Path, sessionId)).IsEqualTo(expected);
    }

    [Test]
    public async Task A_session_with_no_subagent_transcript_is_not_found() {
        Projects.CreateFile(["ws-one", "agent-transcripts", Child, $"{Child}.jsonl"]);

        await Assert.That(CursorSubagentTranscript.Find(Projects.Path, Child)).IsNull();
        await Assert.That(CursorSubagentTranscript.Find(Projects.PathTo("missing"), Child)).IsNull();
    }
}
