using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Antigravity;

public class AntigravityFactsTests {
    const string Planner = """{"step_index":2,"type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-12-15T12:00:02Z","tool_calls":[{"name":"run_command","args":{"CommandLine":"make"}},{"name":"read_file","args":{"Path":"a.cs","StartLine":3,"EndLine":7}}]}""";

    static string Step(int index, string status, string content) =>
        $$"""{"step_index":{{index}},"type":"GENERIC","status":"{{status}}","created_at":"2026-12-15T12:00:10Z","content":"{{content}}"}""";

    static string Calls(int index, int count) =>
        $$"""{"step_index":{{index}},"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{{string.Join(",", Enumerable.Repeat("""{"name":"run_command","args":{"CommandLine":"make"}}""", count))}}]}""";

    static string Prompt(int index) => $$"""{"step_index":{{index}},"type":"USER_INPUT","status":"DONE","content":"go on"}""";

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

    /// The step that failed is the one already shown as running, not the next call still waiting.
    [Test]
    public async Task Progress_written_before_its_call_still_names_the_step_that_ends_it() {
        var uses = FactSource.Read("antigravity", Step(3, "RUNNING", "Building"), Planner, Step(3, "ERROR", "failed"), Step(4, "DONE", "text")).Uses;

        await Assert.That(uses.Select(u => (u.Result!.Outcome!, u.Result.Body))).IsEquivalentTo(
            [(ToolTerms.Outcome.Failed, "failed"), (ToolTerms.Outcome.Succeeded, "text")], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task However_many_steps_run_at_once_each_ends_the_call_it_was_progress_on() {
        const int count = 600;
        var running = Enumerable.Range(1, count).Select(i => Step(i, "RUNNING", $"{i}"));
        var ended   = Enumerable.Range(1, count).Select(i => Step(i, "DONE", $"{i}"));
        var uses    = FactSource.Read("antigravity", [Calls(0, count + 1), .. running, .. ended]).Uses;

        await Assert.That(uses.Select(u => (u.Progress?.Content, u.Result?.Body)).Distinct().Count(u => u.Content is not null && u.Content == u.Body)).IsEqualTo(count);
        await Assert.That(uses.Count(u => u.Result is null)).IsEqualTo(1);
    }

    /// A call that is never answered leaves nothing behind that could push out what is known of one still running.
    [Test]
    public async Task A_command_still_running_is_a_command_after_any_number_of_unanswered_ones() {
        var lost = Enumerable.Range(2, 300).Select(i => Calls(i, 1));
        var use  = FactSource.Read("antigravity", [Calls(0, 1), Step(1, "RUNNING", "Building"), .. lost, Step(1, "DONE", "Command exited with code 2.")]).Uses[0];

        await Assert.That((use.Result!.Outcome, use.Result.Details?.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
    }

    [Test]
    public async Task A_step_that_waits_for_its_call_is_still_running_after_any_number_of_others() {
        var others = Enumerable.Range(2, 300).Select(i => Step(i, "DONE", "text"));
        var use    = FactSource.Read("antigravity", [Step(1, "RUNNING", "Building"), .. others, Calls(0, 1)]).Uses[0];

        await Assert.That((use.State, use.Progress?.Content)).IsEqualTo((ToolUseState.Pending, "Building"));
    }

    /// Every round leaves a call with no result, and has a result that waited for its call: the prompt keeps it from the
    /// calls of earlier rounds.
    [Test]
    public async Task What_is_kept_between_steps_does_not_grow_with_the_conversation() {
        await Assert.That(Saved(rounds: 400)).IsEqualTo(Saved(rounds: 200));

        static int Saved(int rounds) {
            var projection = FactProjection.For("antigravity")!;
            var context    = projection.CreateContext("sess", null);
            for (var step = 1_000; step < 1_000 + 3 * rounds; step += 3) {
                projection.Project(Prompt(step), step, FactSource.Received, context);
                projection.Project(Step(step + 2, "DONE", "text"), step + 1, FactSource.Received, context);
                projection.Project(Calls(step + 1, 2), step + 2, FactSource.Received, context);
            }

            return context.Save().Length;
        }
    }

    /// A prompt between a call and a result says that the result is not the call's, however much came after it.
    [Test]
    public async Task A_result_never_answers_a_call_from_before_an_old_prompt() {
        string[] prompts = [.. Enumerable.Range(4, 100).Select(Prompt)];

        await Assert.That(FactSource.Read("antigravity", [Calls(0, 1), Prompt(2), .. prompts, Step(3, "DONE", "text")]).Uses.Single().Result).IsNull();
        await Assert.That(FactSource.Read("antigravity", [Step(3, "DONE", "text"), Prompt(2), .. prompts, Calls(0, 1)]).Uses.Single().Result).IsNull();
        await Assert.That(FactSource.Read("antigravity", [Step(3, "DONE", "text"), Prompt(0), Prompt(2), .. prompts, Calls(1, 1)]).Uses.Single().Result).IsNull();
        await Assert.That(FactSource.Read("antigravity", [Calls(1, 1), Prompt(0), .. prompts, Step(3, "DONE", "text")]).Uses.Single().Result).IsNotNull();
    }

    /// The same words are a command's own report in its output, and only text in a file.
    [Test]
    public async Task Only_a_command_is_said_to_have_failed_by_its_text() {
        const string text = "Command exited with code 2.";
        var uses = FactSource.Read("antigravity", Planner, Step(3, "DONE", text), Step(4, "DONE", text)).Uses;

        await Assert.That((uses[0].Result!.Outcome, uses[0].Result!.Details?.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
        await Assert.That((uses[1].Result!.Outcome, uses[1].Result!.Details?.ExitCode)).IsEqualTo((ToolTerms.Outcome.Succeeded, null));

        var failed = FactSource.Read("antigravity", Planner, Step(3, "DONE", "ok"), Step(4, "ERROR", text)).Uses[1].Result!;
        await Assert.That((failed.Outcome, failed.Details?.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, null));
    }

    [Test]
    [Arguments("RUN_COMMAND", """ "runCommand":{"combinedOutput":{"full":"Command exited with code 2."}} """, 2)]
    [Arguments("VIEW_FILE", """ "viewFile":{"content":"Command exited with code 2."} """, null)]
    public async Task The_engine_takes_an_exit_code_only_from_a_command(string type, string output, int? exitCode) {
        var line = $$$"""{"trajectoryId":"t","mainTrajectoryUpdate":{"stepsUpdate":{"indices":[4],"steps":[{"type":"CORTEX_STEP_TYPE_{{{type}}}","status":"CORTEX_STEP_STATUS_DONE","metadata":{"toolCall":{"id":"c1"}},{{{output}}} }]}} }""";
        var result = (Kurrent.Agent.Schema.Events.ToolResultReceived)new FactSource(FactProjection.ForHosted("antigravity")!).All([line]).Single().Payload;

        await Assert.That(result.Details?.ExitCode).IsEqualTo(exitCode);
    }

    [Test]
    public async Task A_range_of_lines_is_a_first_line_and_a_count() {
        var read = FactSource.Read("antigravity", Planner).Uses[1].Call!.Operations.Single().FileRead;

        await Assert.That((read.Path, read.FirstLine, read.Limit)).IsEqualTo(("a.cs", 3u, 5u));
    }
}
