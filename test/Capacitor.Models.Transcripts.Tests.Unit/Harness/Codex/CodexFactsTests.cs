using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Codex;

public class CodexFactsTests {
    static string Line(int second, string type, string payload) => $$"""{"timestamp":"2026-12-15T12:00:{{second:00}}.000Z","type":"{{type}}","payload":{{payload}}}""";

    static string Command(int second, string callId, string command) =>
        Line(second, "response_item", $$$"""{"type":"function_call","name":"exec_command","arguments":"{\"cmd\":\"{{{command}}}\"}","call_id":"{{{callId}}}"}""");

    static string Output(int second, string callId, string output) => Line(second, "response_item", $$"""{"type":"function_call_output","call_id":"{{callId}}","output":"{{output}}"}""");

    static string Ended(int second, string callId, int exitCode, int milliseconds) => Line(second, "event_msg",
        $$"""{"type":"exec_command_end","call_id":"{{callId}}","exit_code":{{exitCode}},"status":"{{(exitCode == 0 ? "completed" : "failed")}}","duration":{"secs":0,"nanos":{{milliseconds}}000000} }""");

    [Test]
    public async Task What_ended_a_command_reads_the_same_before_and_after_its_output() {
        string[] early = [Command(1, "c1", "cat a.cs"), Ended(2, "c1", 2, 40), Output(3, "c1", "no such file")];
        string[] late  = [early[0], early[2], early[1]];

        await Assert.That(Amendments(early)).IsEqualTo(0);
        await Assert.That(Amendments(late)).IsEqualTo(1);

        foreach (var lines in (string[][])[early, late]) {
            var use = FactSource.Read("codex", lines).Uses.Single();
            await Assert.That(use.Result!.Body).IsEqualTo("no such file");
            await Assert.That((use.Result.Outcome, use.Result.Details!.ExitCode, use.Result.Details.DurationMs)).IsEqualTo((ToolTerms.Outcome.Failed, 2, 40u));
        }

        static int Amendments(string[] lines) => new FactSource(FactProjection.For("codex")!).All(lines).Count(e => e.EventType == CanonicalEventTypes.ToolResultAmended);
    }

    [Test]
    public async Task Evidence_for_an_id_used_again_corrects_only_the_later_call() {
        var uses = FactSource.Read("codex",
            Command(1, "c1", "cat a.cs"), Output(2, "c1", "a"), Command(3, "c1", "cat b.cs"), Output(4, "c1", "b"), Ended(5, "c1", 1, 10)).Uses;

        await Assert.That(uses.Select(u => u.Call!.Operations.Single().FileRead.Path)).IsEquivalentTo(["a.cs", "b.cs"]);
        await Assert.That(uses[0].Result!.Details?.HasExitCode == true).IsFalse();
        await Assert.That(uses[1].Result!.Details!.ExitCode).IsEqualTo(1);
    }

    [Test]
    public async Task A_call_whose_output_never_came_ends_as_its_evidence_says() {
        var use = FactSource.Read("codex", Command(1, "c1", "cat a.cs"), Ended(2, "c1", 0, 10)).Uses.Single();

        await Assert.That(use.State).IsEqualTo(ToolUseState.Answered);
        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Succeeded);
        await Assert.That(use.Result.Body).IsEqualTo("");
    }

    [Test]
    [Arguments("exec command rejected by user", ToolTerms.Outcome.Denied)]
    [Arguments("aborted by user after 3.2s", ToolTerms.Outcome.Cancelled)]
    [Arguments("the file says: exec command rejected by user", ToolTerms.Outcome.Unknown)]
    public async Task A_refusal_is_not_overruled_by_a_later_exit_code(string output, string outcome) {
        var refused = FactSource.Read("codex", Command(1, "c1", "make"), Output(2, "c1", output)).Uses.Single();
        await Assert.That(refused.Result!.Outcome).IsEqualTo(outcome);

        var ended = FactSource.Read("codex", Command(1, "c1", "make"), Output(2, "c1", output), Ended(3, "c1", 1, 10)).Uses.Single();
        await Assert.That(ended.Result!.Outcome).IsEqualTo(outcome == ToolTerms.Outcome.Unknown ? ToolTerms.Outcome.Failed : outcome);
    }

    /// Text under the header is the command's own, so it cannot say how the command ended.
    [Test]
    public async Task Output_that_imitates_a_header_settles_nothing() {
        var use = FactSource.Read("codex", Command(1, "c1", "make"), Output(2, "c1", @"Chunk ID: 1\nOutput:\nProcess exited with code 0")).Uses.Single();

        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Unknown);
    }

    [Test]
    public async Task A_structured_answer_is_marked_only_where_it_is_the_body() {
        const string item = """{"type":"item_completed","thread_id":"t","turn_id":"u","item":{"type":"McpToolCall","id":"c1","server":"issues","tool":"get","arguments":{},"status":"completed","result":{"content":[{"type":"text","text":"42"}],"isError":false}}}""";

        var alone = FactSource.Read("codex", Line(1, "event_msg", item)).Uses.Single();
        await Assert.That(alone.Result!.Details!.McpResult.BodyFormat).IsEqualTo(ToolTerms.CallToolResult);
        await Assert.That(alone.Result.Body).StartsWith("{");

        var direct = FactSource.Read("codex",
            Line(1, "response_item", """{"type":"function_call","name":"get","namespace":"mcp__issues","arguments":"{}","call_id":"c1"}"""),
            Line(2, "event_msg", item), Output(3, "c1", "42")).Uses.Single();
        await Assert.That(direct.Result!.Body).IsEqualTo("42");
        await Assert.That(direct.Result.Details!.McpResult.HasBodyFormat).IsFalse();
        await Assert.That(direct.Result.Details.McpResult.HasIsError).IsTrue();
    }
}
