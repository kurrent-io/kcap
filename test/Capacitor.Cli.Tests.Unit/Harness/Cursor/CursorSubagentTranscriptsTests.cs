using Capacitor.Cli.Harness.Cursor;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.Harness.Cursor;

public class CursorSubagentTranscriptsTests {
    const string Parent = "33333333-3333-3333-3333-333333333333";

    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task under_lists_each_session_named_transcript_but_not_the_parent_or_stray_files() {
        var parentDir = Tmp.CreateDir(Parent);
        Tmp.CreateFile($"{Parent}/subagents/44444444-4444-4444-4444-444444444444.jsonl", "{}\n");
        Tmp.CreateFile($"{Parent}/subagents/55555555-5555-5555-5555-555555555555.jsonl", "{}\n");
        Tmp.CreateFile($"{Parent}/subagents/{Parent}.jsonl", "{}\n");
        Tmp.CreateFile($"{Parent}/subagents/notes.jsonl", "{}\n");
        Tmp.CreateFile($"{Parent}/subagents/66666666-6666-6666-6666-666666666666.json", "{}\n");

        var found = CursorSubagentTranscripts.Under(parentDir);

        await Assert.That(found.Select(f => f.ChildSessionId)).IsEquivalentTo(
            ["44444444444444444444444444444444", "55555555555555555555555555555555"], CollectionOrdering.Any);
    }

    [Test]
    public async Task under_finds_nothing_beneath_a_directory_not_named_for_a_session() {
        var notASession = Tmp.CreateDir("scratch");
        Tmp.CreateFile("scratch/subagents/44444444-4444-4444-4444-444444444444.jsonl", "{}\n");

        await Assert.That(CursorSubagentTranscripts.Under(notASession)).IsEmpty();
    }
}
