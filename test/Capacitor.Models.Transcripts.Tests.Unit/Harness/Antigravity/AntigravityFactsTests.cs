using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Antigravity;

public class AntigravityFactsTests {
    const string Planner = """{"step_index":2,"type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-12-15T12:00:02Z","tool_calls":[{"name":"run_command","args":{"CommandLine":"make"}},{"name":"read_file","args":{"Path":"a.cs","StartLine":3,"EndLine":7}}]}""";

    static string Step(int index, string status, string content) =>
        $$"""{"step_index":{{index}},"type":"GENERIC","status":"{{status}}","created_at":"2026-12-15T12:00:{{index + 10}}Z","content":"{{content}}"}""";

    [Test]
    public async Task A_step_written_while_it_runs_is_progress_on_the_call_it_later_answers() {
        var pending = FactSource.Read("antigravity", Planner, Step(3, "RUNNING", "Building")).Uses[0];
        await Assert.That(pending.State).IsEqualTo(ToolUseState.Pending);
        await Assert.That(pending.Progress!.Content).IsEqualTo("Building");

        var uses = FactSource.Read("antigravity", Planner, Step(3, "RUNNING", "Building"), Step(4, "DONE", "Showing lines 3-7 of 9"), Step(3, "DONE", @"Command exited with code 2.\n\nCommand output:\nno")).Uses;
        await Assert.That(uses.Count).IsEqualTo(2);
        await Assert.That((uses[0].Result!.Outcome, uses[0].Result!.Details!.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
        await Assert.That(uses[1].Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Succeeded);
    }

    [Test]
    public async Task Results_written_before_the_step_that_called_them_keep_their_own_status() {
        var uses = FactSource.Read("antigravity", Step(3, "ERROR", "denied"), Step(4, "DONE", "text"), Planner).Uses;

        await Assert.That(uses.Select(u => u.Result!.Outcome!)).IsEquivalentTo([ToolTerms.Outcome.Failed, ToolTerms.Outcome.Succeeded], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_range_of_lines_is_a_first_line_and_a_count() {
        var read = FactSource.Read("antigravity", Planner).Uses[1].Call!.Operations.Single().FileRead;

        await Assert.That((read.Path, read.FirstLine, read.Limit)).IsEqualTo(("a.cs", 3u, 5u));
    }
}
