using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;
using TUnit.Assertions.Enums;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Codex;

public class CodexFactsTests {
    static string Line(int second, string type, string payload) => $$"""{"timestamp":"2026-12-15T12:00:{{second:00}}.000Z","type":"{{type}}","payload":{{payload}}}""";

    static string Command(int second, string callId, string command) =>
        Line(second, "response_item", $$"""{"type":"function_call","name":"exec_command","arguments":"{\"cmd\":\"{{command}}\"}","call_id":"{{callId}}"}""");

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

    static string Turn(int second, string turn) => Line(second, "turn_context", $$"""{"turn_id":"{{turn}}","cwd":"/w"}""");

    static string Completed(int second, string turn, string item) => Line(second, "event_msg", $$"""{"type":"item_completed","thread_id":"t","turn_id":"{{turn}}","item":{{item}}}""");

    [Test]
    public async Task An_output_written_before_its_call_is_still_the_one_its_evidence_completes() {
        var use = FactSource.Read("codex", Output(1, "c1", "no such file"), Command(2, "c1", "cat a.cs"), Ended(3, "c1", 2, 40)).Uses.Single();

        await Assert.That(use.Result!.Body).IsEqualTo("no such file");
        await Assert.That((use.Result.Outcome, use.Result.Details!.ExitCode, use.Result.Details.DurationMs)).IsEqualTo((ToolTerms.Outcome.Failed, 2, 40u));
    }

    /// Which lines above an output are a header is only known once its call says which tool wrote it.
    [Test]
    [Arguments("exec_command", "cmd", @"Process exited with code 2\nOutput:\nno", ToolTerms.Outcome.Failed)]
    [Arguments("exec", "input", @"Script completed\nOutput:\nok", ToolTerms.Outcome.Succeeded)]
    [Arguments("update_plan", "plan", @"Process exited with code 2\nOutput:\nno", ToolTerms.Outcome.Unknown)]
    public async Task An_output_written_before_its_call_ends_it_as_its_header_says(string tool, string argument, string output, string outcome) {
        var call = Line(2, "response_item", $$"""{"type":"function_call","name":"{{tool}}","arguments":"{\"{{argument}}\":\"x\"}","call_id":"c1"}""");
        var use  = FactSource.Read("codex", Output(1, "c1", output), call).Uses.Single();

        await Assert.That((use.Call!.ToolName, use.Result!.Outcome)).IsEqualTo((tool, outcome));
        await Assert.That(use.Result.Details?.HasExitCode == true).IsEqualTo(tool == "exec_command");
    }

    /// The lines are the server's own text, whatever its tool is called.
    [Test]
    public async Task What_a_server_returns_is_not_read_as_a_header_of_a_tool_of_Codex() {
        var call   = Line(1, "response_item", """{"type":"function_call","namespace":"mcp__logs__","name":"exec_command","arguments":"{}","call_id":"c1"}""");
        var output = Output(2, "c1", @"Process exited with code 2\nOutput:\nexample");

        foreach (var lines in (string[][])[[call, output], [output, call]]) {
            var result = FactSource.Read("codex", lines).Uses.Single().Result!;

            await Assert.That((result.Outcome, result.Details?.HasExitCode == true)).IsEqualTo((ToolTerms.Outcome.Unknown, false));
        }
    }

    /// Until the source ends, an output written first may belong to an earlier call with the same id.
    [Test]
    public async Task An_output_with_no_call_does_not_take_the_evidence_of_a_later_one() {
        var uses = FactSource.Read("codex", Output(1, "c1", @"Process exited with code 0\nOutput:\nstray"), Command(2, "c1", "cat a.cs"), Ended(3, "c1", 2, 40), Output(4, "c1", "no such file")).Uses;

        await Assert.That(uses.Select(u => (u.Result!.Body, u.Result.Outcome!))).IsEquivalentTo([("Process exited with code 0\nOutput:\nstray", ToolTerms.Outcome.Unknown), ("no such file", ToolTerms.Outcome.Failed)]);
    }

    [Test]
    [Arguments("T1", "T2")]
    [Arguments("T1", "T1")]
    public async Task An_item_that_is_another_call_under_a_known_id_is_a_call_of_its_own(string first, string second) {
        var uses = FactSource.Read("codex",
            Turn(1, first), Command(2, "c1", "make"), Output(3, "c1", @"Process exited with code 0\nOutput:\nok"), Turn(4, second),
            Completed(5, second, """{"type":"McpToolCall","id":"c1","server":"issues","tool":"get","arguments":{},"status":"failed","error":{"message":"gone"}}""")).Uses;

        await Assert.That(uses.Select(u => (u.Call!.ToolName, u.Result!.Outcome!))).IsEquivalentTo([("exec_command", ToolTerms.Outcome.Succeeded), ("get", ToolTerms.Outcome.Failed)]);
    }

    [Test]
    public async Task The_same_command_under_a_known_id_in_another_turn_is_a_call_of_its_own() {
        var uses = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "make"), Output(3, "c1", @"Process exited with code 0\nOutput:\nok"), Turn(4, "T2"),
            Completed(5, "T2", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"failed","exit_code":2}""")).Uses;

        await Assert.That(uses.Select(u => u.Result!.Outcome!)).IsEquivalentTo([ToolTerms.Outcome.Succeeded, ToolTerms.Outcome.Failed]);
    }

    /// A command left running ends in a later turn, under the turn that started it.
    [Test]
    public async Task Evidence_that_names_the_turn_of_its_call_amends_it_after_that_turn() {
        var use = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "make"), Output(3, "c1", "started"), Turn(4, "T2"),
            Completed(5, "T1", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"failed","exit_code":2}""")).Uses.Single();

        await Assert.That((use.Result!.Outcome, use.Result.Details!.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
    }

    [Test]
    public async Task Two_records_of_how_a_call_ended_add_up_on_either_side_of_its_output() {
        var ended = Line(2, "event_msg", """{"type":"exec_command_end","call_id":"c1","exit_code":2,"status":"failed","stderr":"boom","duration":{"secs":0,"nanos":40000000} }""");
        var item  = Completed(3, "T1", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"failed","exit_code":2}""");

        foreach (var lines in (string[][])[[ended, item, Output(4, "c1", "no")], [Output(4, "c1", "no"), ended, item], [ended, Output(4, "c1", "no"), item], [ended, item]]) {
            var result = FactSource.Read("codex", [Turn(0, "T1"), Command(1, "c1", "make"), .. lines]).Uses.Single().Result!;

            await Assert.That((result.Outcome, result.Details!.ExitCode, result.Details.DurationMs)).IsEqualTo((ToolTerms.Outcome.Failed, 2, 40u));
            await Assert.That(result.Extensions["codex"].Fields["exec"].StructValue.Fields["stderr"].StringValue).IsEqualTo("boom");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task However_many_calls_wait_for_an_output_each_keeps_how_it_ended(bool withOutputs) {
        var calls = Enumerable.Range(0, 70).ToList();
        string[] lines = [
            .. calls.SelectMany(i => (string[])[Command(1, $"c{i}", $"make {i}"), Ended(2, $"c{i}", 0, 10)]),
            .. withOutputs ? calls.Select(i => Output(3, $"c{i}", $"made {i}")) : [],
        ];

        await Assert.That(FactSource.Read("codex", lines).Uses.Select(u => (u.Call?.CallId, u.Result?.Outcome, u.Result?.Body))).IsEquivalentTo(
            calls.Select(i => ((string?)$"c{i}", (string?)ToolTerms.Outcome.Succeeded, (string?)(withOutputs ? $"made {i}" : ""))));
    }

    static string EndedIn(int second, string turn, string callId, int exitCode) =>
        Line(second, "event_msg", $$"""{"type":"exec_command_end","turn_id":"{{turn}}","call_id":"{{callId}}","exit_code":{{exitCode}},"status":"failed"}""");

    static string CompletedCommand(int second, string turn, string callId, int exitCode) =>
        Completed(second, turn, $$"""{"type":"CommandExecution","id":"{{callId}}","command":["make"],"status":"{{(exitCode == 0 ? "completed" : "failed")}}","exit_code":{{exitCode}}}""");

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_late_ending_finds_its_call_after_the_id_is_used_again(bool secondIsAnswered) {
        string[] lines = [
            Turn(1, "T1"), Command(2, "c1", "cat a.cs"), Output(3, "c1", "started"), Turn(4, "T2"), Command(5, "c1", "cat b.cs"),
            .. secondIsAnswered ? (string[])[Output(6, "c1", @"Process exited with code 0\nOutput:\nb")] : [],
        ];

        foreach (var ending in (string[][])[[EndedIn(7, "T1", "c1", 2)], [CompletedCommand(7, "T1", "c1", 2)], [EndedIn(7, "T1", "c1", 2), CompletedCommand(8, "T1", "c1", 2)]]) {
            var uses = FactSource.Read("codex", [.. lines, .. ending]).Uses;

            await Assert.That(uses.Select(u => u.Call!.Operations.Single().FileRead.Path)).IsEquivalentTo(["a.cs", "b.cs"], CollectionOrdering.Matching);
            await Assert.That((uses[0].Result!.Outcome, uses[0].Result!.Details!.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
            await Assert.That(uses[1].Result?.Outcome).IsEqualTo(secondIsAnswered ? ToolTerms.Outcome.Succeeded : null);
        }
    }

    /// The second call's output comes before that call, so for a while the last thing known by the id has no turn.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_late_ending_finds_its_call_past_an_output_that_came_first(bool secondIsCalled) {
        string[] lines = [
            Turn(1, "T1"), Command(2, "c1", "cat a.cs"), Output(3, "c1", "started"), Turn(4, "T2"), Output(5, "c1", @"Process exited with code 0\nOutput:\nb"),
            .. secondIsCalled ? (string[])[Command(6, "c1", "cat b.cs")] : [],
        ];

        foreach (var ending in (string[])[EndedIn(7, "T1", "c1", 2), CompletedCommand(7, "T1", "c1", 2)]) {
            var uses = FactSource.Read("codex", [.. lines, ending]).Uses;

            var first = uses.Single(u => u.Call?.Operations.Single().FileRead.Path == "a.cs");
            await Assert.That((first.Result!.Body, first.Result.Outcome, first.Result.Details!.ExitCode)).IsEqualTo(("started", ToolTerms.Outcome.Failed, 2));

            // Only its call says that the lines above the output are a header.
            var second = uses.Single(u => u != first);
            await Assert.That((second.Call?.Operations.Single().FileRead.Path, second.Result!.Outcome)).IsEqualTo(secondIsCalled ? ("b.cs", ToolTerms.Outcome.Succeeded) : (null, ToolTerms.Outcome.Unknown));
        }
    }

    static string CommandOf(int second, string turn, string callId, string command) => Line(second, "response_item",
        $$$"""{"type":"function_call","name":"exec_command","arguments":"{\"cmd\":\"{{{command}}}\"}","call_id":"{{{callId}}}","internal_chat_message_metadata_passthrough":{"turn_id":"{{{turn}}}"}}""");

    [Test]
    public async Task A_call_belongs_to_the_turn_its_record_names() {
        var use = FactSource.Read("codex", Turn(1, "T1"), Turn(2, "T2"), CommandOf(3, "T1", "c1", "cat a.cs"), Output(4, "c1", "started"), EndedIn(5, "T1", "c1", 2)).Uses.Single();

        await Assert.That((use.Result!.Outcome, use.Result.Details!.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
    }

    /// A script's call completes while the script runs on, so the status beside an output says how the call ended only once
    /// the tool is known.
    [Test]
    [Arguments("exec", "input", @"Script running with cell ID 1\nOutput:\n", "completed", ToolTerms.Outcome.Unknown)]
    [Arguments("exec", "input", "partial", "completed", ToolTerms.Outcome.Unknown)]
    [Arguments("exec", "input", "partial", "failed", ToolTerms.Outcome.Failed)]
    [Arguments("exec", "input", @"Script completed\nOutput:\n", "failed", ToolTerms.Outcome.Succeeded)]
    [Arguments("update_plan", "plan", @"Script running with cell ID 1\nOutput:\n", "completed", ToolTerms.Outcome.Succeeded)]
    [Arguments("exec_command", "cmd", @"Process exited with code 2\nOutput:\n", "completed", ToolTerms.Outcome.Failed)]
    public async Task A_status_reads_the_same_on_either_side_of_its_call(string tool, string argument, string output, string status, string outcome) {
        var call   = Line(1, "response_item", $$"""{"type":"function_call","name":"{{tool}}","arguments":"{\"{{argument}}\":\"x\"}","call_id":"c1"}""");
        var answer = Line(2, "response_item", $$"""{"type":"function_call_output","call_id":"c1","status":"{{status}}","output":"{{output}}"}""");

        foreach (var lines in (string[][])[[call, answer], [answer, call]])
            await Assert.That(FactSource.Read("codex", lines).Uses.Single().Result!.Outcome).IsEqualTo(outcome);
    }

    [Test]
    public async Task An_ending_outweighs_the_status_beside_an_output_in_any_order() {
        var call   = Command(1, "c1", "make");
        var answer = Line(2, "response_item", """{"type":"function_call_output","call_id":"c1","status":"completed","output":"no"}""");
        var ending = EndedIn(3, "T1", "c1", 2);

        foreach (var lines in (string[][])[[call, answer, ending], [call, ending, answer], [answer, call, ending], [answer, ending, call], [ending, answer, call], [ending, call, answer]]) {
            var use = FactSource.Read("codex", [Turn(0, "T1"), .. lines]).Uses.Single();

            await Assert.That((use.Call?.ToolName, use.Result!.Body)).IsEqualTo(("exec_command", "no"));
            await Assert.That((use.Result.Outcome, use.Result.Details!.ExitCode)).IsEqualTo((ToolTerms.Outcome.Failed, 2));
        }
    }

    /// A patch's record leaves out the exit code, so the output's own header still has it to say.
    [Test]
    public async Task An_ending_without_an_exit_code_leaves_the_one_in_the_header() {
        var call   = Command(1, "c1", "apply_patch");
        var answer = Output(2, "c1", @"Process exited with code 0\nOutput:\ndone");
        var ending = Line(3, "event_msg", """{"type":"patch_apply_end","turn_id":"T1","call_id":"c1","success":true,"changes":{"a.cs":{"type":"add","content":"a"}} }""");

        foreach (var lines in (string[][])[[call, answer, ending], [answer, ending, call], [ending, answer, call]]) {
            var result = FactSource.Read("codex", [Turn(0, "T1"), .. lines]).Uses.Single().Result!;

            await Assert.That((result.Outcome, result.Details!.HasExitCode, result.Details.AppliedChanges?.Items.Count)).IsEqualTo((ToolTerms.Outcome.Succeeded, true, 1));
        }
    }

    /// What a command changed, and that it completed, do not say that it worked. Its exit code does, and says so whatever a
    /// patch it made came to.
    [Test]
    [Arguments(2, true, ToolTerms.Outcome.Failed)]
    [Arguments(0, false, ToolTerms.Outcome.Succeeded)]
    [Arguments(null, true, ToolTerms.Outcome.Failed)]
    public async Task A_command_ends_as_its_exit_code_says_in_any_order(int? exitCode, bool isPatched, string outcome) {
        string[] lines = [
            Command(1, "c1", "apply_patch"), Output(2, "c1", exitCode is 2 ? @"Process exited with code 2\nOutput:\nno" : "no"),
            Line(3, "event_msg", $$"""{"type":"patch_apply_end","turn_id":"T1","call_id":"c1","success":{{(isPatched ? "true" : "false")}},"changes":{"a.cs":{"type":"add","content":"a"} } }"""),
            Completed(4, "T1", $$"""{"type":"CommandExecution","id":"c1","command":["make"],"status":"{{(exitCode is null ? "failed" : "completed")}}"}"""),
            .. exitCode is { } code ? (string[])[EndedIn(5, "T1", "c1", code)] : [],
        ];

        int? changes = isPatched ? 1 : null;

        // An item that comes before the request records a call of its own.
        foreach (var order in Orders(lines).Where(o => Array.IndexOf(o, lines[0]) < Array.IndexOf(o, lines[3]))) {
            var  result = FactSource.Read("codex", [Turn(0, "T1"), .. order]).Uses.Single().Result!;
            int? ended  = result.Details is { HasExitCode: true } details ? details.ExitCode : null;

            await Assert.That((result.Outcome, ended, result.Details?.AppliedChanges?.Items.Count)).IsEqualTo((outcome, exitCode, changes)).Because(string.Join(", ", order.Select(l => Array.IndexOf(lines, l))));
        }
    }

    /// Each record has evidence the other lacks, and no typed field for it.
    [Test]
    public async Task A_command_that_patches_keeps_what_both_of_its_endings_say_in_any_order() {
        string[] lines = [
            Output(2, "c1", "no"),
            Line(3, "event_msg", """{"type":"patch_apply_end","turn_id":"T1","call_id":"c1","success":true,"changes":{"a.cs":{"type":"add","content":"text"} } }"""),
            Line(4, "event_msg", """{"type":"exec_command_end","turn_id":"T1","call_id":"c1","exit_code":2,"status":"failed","stderr":"boom"}"""),
        ];

        foreach (var order in Orders(lines)) {
            var said = FactSource.Read("codex", [Turn(0, "T1"), Command(1, "c1", "apply_patch"), .. order]).Uses.Single().Result!.Extensions["codex"].Fields;

            await Assert.That(said.Keys).IsEquivalentTo(["exec", "patch"]).Because(string.Join(", ", order.Select(l => Array.IndexOf(lines, l))));
            await Assert.That(said["exec"].StructValue.Fields["stderr"].StringValue).IsEqualTo("boom");
        }
    }

    /// A server refuses an event over the budget, and with it every event behind it. Records that fit on their own need not
    /// fit together.
    [Test]
    public async Task However_much_is_recorded_of_an_ending_each_event_stays_in_its_budget() {
        var mcp = Line(1, "response_item", """{"type":"function_call","namespace":"mcp__docs__","name":"get","arguments":"{}","call_id":"c1"}""");
        await AssertFits(mcp, Output(2, "c1", "text"), Completed(3, "T1", $$"""{"type":"McpToolCall","id":"c1","server":"docs","tool":"{{new string('t', 9_000)}}","status":"completed"}"""));

        for (var length = 900; length < 1_020; length++) {
            var changes = string.Join(",", Enumerable.Range(0, 16).Select(i => $$"""  "{{i:00}}{{new string('p', length)}}":{"type":"add"} """));
            var patched = Line(2, "event_msg", $$"""{"type":"patch_apply_end","turn_id":"T1","call_id":"c1","success":true,"changes":{ {{changes}} } }""");
            var printed = Completed(3, "T1", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"completed","aggregated_output":"text"}""");

            await AssertFits(Command(1, "c1", "apply_patch"), patched, Ended(3, "c1", 2, 40), Output(4, "c1", "no"));
            await AssertFits(Command(1, "c1", "apply_patch"), patched, printed);
        }

        static async Task AssertFits(params string[] lines) {
            var events = new FactSource(FactProjection.For("codex")!).All([Turn(0, "T1"), .. lines]);

            await Assert.That(events.Select(e => ToolFactCheck.Fault(e.Payload, e.EventId)).OfType<string>()).IsEmpty();
            await Assert.That(RecordedEvents.Read([.. events]).Uses.Single().Result!.Details!.Partial).IsTrue();
        }
    }

    [Test]
    [Arguments(4294967, 295, 4294967295u)]
    [Arguments(4294967, 296, null)]
    [Arguments(4294968, 1, null)]
    public async Task The_longest_duration_that_fits_is_kept(int seconds, int milliseconds, uint? expected) {
        var ended   = Line(3, "event_msg", $$"""{"type":"exec_command_end","call_id":"c1","exit_code":0,"duration":{"secs":{{seconds}},"nanos":{{milliseconds}}000000} }""");
        var details = FactSource.Read("codex", Command(1, "c1", "make"), Output(2, "c1", "ok"), ended).Uses.Single().Result!.Details!;

        uint? duration = details.HasDurationMs ? details.DurationMs : null;

        await Assert.That(duration).IsEqualTo(expected);
    }

    static string Hosted(string method, string turn, string id, string status) =>
        $$$"""{"method":"item/{{{method}}}","params":{"threadId":"t","turnId":"{{{turn}}}","item":{"type":"commandExecution","id":"{{{id}}}","command":"make","status":"{{{status}}}"} }}""";

    /// Only a turn makes an item's id its own, and a reader sees the id alone.
    [Test]
    public async Task An_item_id_used_again_in_a_later_turn_ends_the_item_of_its_own_turn() {
        string[] lines = [
            Hosted("started", "T1", "c1", "inProgress"), Hosted("started", "T2", "c1", "inProgress"),
            Hosted("completed", "T2", "c1", "completed"), Hosted("completed", "T1", "c1", "failed"),
        ];
        var uses = RecordedEvents.Read([.. new FactSource(FactProjection.ForHosted("codex")!).All(lines)]).Uses;

        await Assert.That(uses.Select(u => u.Result!.Outcome!)).IsEquivalentTo([ToolTerms.Outcome.Failed, ToolTerms.Outcome.Succeeded], CollectionOrdering.Matching);

        var unstarted = RecordedEvents.Read([.. new FactSource(FactProjection.ForHosted("codex")!).All([lines[0], lines[2], lines[3]])]).Uses;
        await Assert.That(unstarted.Select(u => u.Result!.Outcome!)).IsEquivalentTo([ToolTerms.Outcome.Failed, ToolTerms.Outcome.Succeeded], CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_item_id_used_again_long_after_an_item_that_never_ended_ends_its_own() {
        var source = new FactSource(FactProjection.ForHosted("codex")!, restarts: false);
        var uses   = RecordedEvents.Read([.. source.All([
            Hosted("started", "T1", "c1", "inProgress"),
            .. Enumerable.Range(0, 600).Select(i => Hosted("started", "T2", $"other{i}", "inProgress")),
            Hosted("started", "T3", "c1", "inProgress"), Hosted("completed", "T3", "c1", "completed"),
        ])]).Uses;

        await Assert.That(uses.Count).IsEqualTo(602);
        await Assert.That(uses[0].Result).IsNull();
        await Assert.That(uses[^1].Result?.Outcome).IsEqualTo(ToolTerms.Outcome.Succeeded);
    }

    /// The first result was written while its item alone had the id, so it doesn't name its call.
    [Test]
    public async Task A_page_without_the_first_call_does_not_give_its_result_to_a_later_item_with_the_id() {
        var events = new FactSource(FactProjection.ForHosted("codex")!).All([
            Hosted("started", "T1", "c1", "inProgress"), Hosted("completed", "T1", "c1", "failed"), Hosted("started", "T2", "c1", "inProgress"),
        ]);

        await Assert.That(RecordedEvents.ReadPage([.. events.Skip(1)]).Uses.Select(u => (u.Call is null, u.Result?.Outcome))).IsEquivalentTo(
            [(true, (string?)ToolTerms.Outcome.Failed), (false, null)], CollectionOrdering.Matching);
    }

    /// The item is long forgotten, so its call comes again as well, and the result names the call.
    [Test]
    public async Task An_item_reported_again_long_after_it_ended_changes_nothing() {
        var source = new FactSource(FactProjection.ForHosted("codex")!, restarts: false);
        var ended  = Hosted("completed", "T1", "c1", "completed");
        var first  = source.All([Hosted("started", "T1", "c1", "inProgress"), ended, .. Enumerable.Range(0, 600).SelectMany(i => (string[])[Hosted("started", "T2", $"other{i}", "inProgress"), Hosted("completed", "T2", $"other{i}", "completed")])]);
        var again  = source.Project(ended).Events;

        await Assert.That(again.Select(e => e.EventId)).IsEquivalentTo(first.Take(2).Select(e => e.EventId), CollectionOrdering.Matching);
        await Assert.That(again[1].Payload).IsNotEqualTo(first[1].Payload);
        await Assert.That(Rows([.. first, .. again])).IsEquivalentTo(Rows([.. first]), CollectionOrdering.Matching);

        static IEnumerable<string> Rows(CanonicalEvent[] events) => RecordedEvents.Read(events).Uses.Select(u => $"{u.Key} {u.At:O} {u.State} {u.Result?.At:O} {u.Result?.Outcome}");
    }

    [Test]
    public async Task An_item_whose_id_is_its_own_says_nothing_more_of_its_call() {
        var events = new FactSource(FactProjection.ForHosted("codex")!).All([
            Hosted("started", "T1", "c1", "inProgress"), Hosted("started", "T1", "c2", "inProgress"), Hosted("completed", "T1", "c1", "completed"),
        ]);

        await Assert.That(events.Select(e => e.Payload).OfType<ToolResultReceived>().Single().Extensions).IsEmpty();
    }

    /// Nothing tells which of two records is right, so the one that reports a failure is kept, with its own code.
    [Test]
    [Arguments(2, 0, 0, 2)]
    [Arguments(0, 2, 0, 2)]
    [Arguments(0, 0, 2, 2)]
    [Arguments(0, 2, 3, 3)]
    [Arguments(0, -1, 0, -1)]
    [Arguments(0, 0, 0, 0)]
    public async Task Records_with_different_exit_codes_come_to_the_same_in_any_order(int header, int ending, int item, int exitCode) {
        string[] lines = [
            Command(1, "c1", "make"), Output(2, "c1", $@"Process exited with code {header}\nOutput:\nno"), EndedIn(3, "T1", "c1", ending), CompletedCommand(4, "T1", "c1", item),
        ];

        foreach (var order in Orders(lines).Where(o => Array.IndexOf(o, lines[0]) < Array.IndexOf(o, lines[3]))) {
            var result = FactSource.Read("codex", [Turn(0, "T1"), .. order]).Uses.Single().Result!;

            await Assert.That((result.Outcome, result.Details!.ExitCode)).IsEqualTo((exitCode == 0 ? ToolTerms.Outcome.Succeeded : ToolTerms.Outcome.Failed, exitCode))
                .Because(string.Join(", ", order.Select(l => Array.IndexOf(lines, l))));
        }
    }

    static IEnumerable<string[]> Orders(string[] lines) =>
        lines.Length < 2 ? [lines] : lines.SelectMany((first, i) => Orders([.. lines[..i], .. lines[(i + 1)..]]).Select(rest => (string[])[first, .. rest]));

    /// The ending names the turn of a call that was never recorded, so the output it ends is not the later call's.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_output_that_ended_in_one_turn_does_not_answer_a_call_of_another(bool secondIsAnswered) {
        foreach (var first in (string[][])[
            [Output(1, "c1", "a")], [Output(1, "c1", "a"), EndedIn(2, "T1", "c1", 2)], [EndedIn(1, "T1", "c1", 2), Output(2, "c1", "a")],
            [Output(1, "c1", "a"), EndedIn(2, "T1", "c1", 2), CompletedCommand(2, "T1", "c1", 2)],
        ]) {
            string[] lines = [
                Turn(0, "T1"), .. first, Turn(3, "T2"), Command(4, "c1", "cat b.cs"),
                .. secondIsAnswered ? (string[])[Output(5, "c1", @"Process exited with code 0\nOutput:\nb")] : [],
                CompletedCommand(6, "T1", "c1", 3),
            ];
            var uses = FactSource.Read("codex", lines).Uses;

            var orphan = uses.Single(u => u.Call is null);
            await Assert.That((orphan.Gap, orphan.Result!.Body, orphan.Result.Outcome, orphan.Result.Details!.ExitCode)).IsEqualTo((ToolUseGap.NoCall, "a", ToolTerms.Outcome.Failed, 3));
            await Assert.That(uses.Single(u => u.Call is not null).Result?.Outcome).IsEqualTo(secondIsAnswered ? ToolTerms.Outcome.Succeeded : null);
        }
    }

    [Test]
    public async Task A_late_ending_settles_the_call_of_its_turn_that_got_no_output() {
        var uses = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "cat a.cs"), Turn(3, "T2"), Command(4, "c1", "cat b.cs"), CompletedCommand(5, "T1", "c1", 2), EndedIn(6, "T1", "c1", 2)).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Outcome, u.Gap))).IsEquivalentTo(
            [((string?)"a.cs", (string?)ToolTerms.Outcome.Failed, ToolUseGap.None), ("b.cs", null, ToolUseGap.None)], CollectionOrdering.Matching);
    }

    static string OutputOf(int second, string turn, string callId, string output) => Line(second, "response_item",
        $$$"""{"type":"function_call_output","call_id":"{{{callId}}}","output":"{{{output}}}","internal_chat_message_metadata_passthrough":{"turn_id":"{{{turn}}}"}}""");

    /// The ending names no turn, so it is the last call's, whichever was answered last.
    [Test]
    [Arguments("T1", "T2")]
    [Arguments("T2", "T1")]
    public async Task An_output_answers_the_call_of_the_turn_it_names(string first, string second) {
        var uses = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "cat T1"), Turn(3, "T2"), Command(4, "c1", "cat T2"), OutputOf(5, first, "c1", first), OutputOf(6, second, "c1", second), Ended(7, "c1", 3, 10)).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Body, u.Result?.Details?.ExitCode))).IsEquivalentTo(
            [((string?)"T1", (string?)"T1", (int?)null), ("T2", "T2", 3)]);
    }

    /// Each record names its turn, so nothing but that decides whose it is: not its place, nor what is missing.
    [Test]
    public async Task The_records_of_two_calls_with_one_id_find_their_own_call_in_any_order() {
        string[] lines = [
            CommandOf(1, "T1", "c1", "cat 1"), OutputOf(2, "T1", "c1", "1"), EndedIn(3, "T1", "c1", 1),
            CommandOf(4, "T2", "c1", "cat 2"), OutputOf(5, "T2", "c1", "2"), EndedIn(6, "T2", "c1", 2),
        ];
        var wrong = new List<string>();

        foreach (var order in Partial([.. Enumerable.Range(0, lines.Length)])) {
            var uses = FactSource.Read("codex", [.. order.Select(i => lines[i])]).Uses
                .Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Body, u.Result?.Details?.ExitCode));
            if (!Expected(0, "1").Concat(Expected(3, "2")).ToHashSet().SetEquals(uses)) wrong.Add(string.Join(' ', order));

            IEnumerable<(string?, string?, int?)> Expected(int first, string call) {
                var (asked, answered, ended) = (order.Contains(first), order.Contains(first + 1), order.Contains(first + 2));
                return asked || answered || ended ? [(asked ? call : null, answered ? call : ended ? "" : null, ended ? int.Parse(call) : null)] : [];
            }
        }

        await Assert.That(wrong).IsEmpty();

        static IEnumerable<int[]> Partial(int[] records) => records.SelectMany(first => Partial([.. records.Where(r => r != first)]).Select(rest => (int[])[first, .. rest])).Prepend([]);
    }

    /// Nothing says which turn the second call is of, and that is less than what is known of the first.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_output_answers_the_call_known_to_be_of_its_turn_before_one_that_may_be(bool endsFirst) {
        const string output = @"Process exited with code 2\nOutput:\na";

        var uses = FactSource.Read("codex", [
            CommandOf(1, "T1", "c1", "cat a.cs"), Command(2, "c1", "cat b.cs"), .. endsFirst ? (string[])[EndedIn(3, "T1", "c1", 2)] : [], OutputOf(4, "T1", "c1", output),
        ]).Uses;

        await Assert.That((uses[0].Call?.Operations.Single().FileRead.Path, uses[0].Result?.Details?.ExitCode)).IsEqualTo(("a.cs", 2));
        await Assert.That((uses[1].Call?.Operations.Single().FileRead.Path, uses[1].Result)).IsEqualTo(("b.cs", null));
        await Assert.That(uses.Count).IsEqualTo(2);
    }

    [Test]
    public async Task An_output_answers_the_call_of_its_turn_past_one_of_another_turn_that_came_first() {
        var uses = FactSource.Read("codex", Turn(1, "T1"), Output(2, "c1", "a"), Turn(3, "T2"), Output(4, "c1", "b"), EndedIn(5, "T2", "c1", 2), Command(6, "c1", "cat b.cs")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.ToolName, u.Result?.Body, u.Result?.Details?.ExitCode, u.Gap))).IsEquivalentTo(
            [((string?)null, (string?)"a", (int?)null, ToolUseGap.NoCall), ("exec_command", "b", 2, ToolUseGap.None)]);
    }

    /// The item is a call that is written without a result.
    [Test]
    public async Task A_call_and_its_output_belong_together_after_an_item_of_another_turn_took_their_id() {
        var looked = Completed(2, "T1", """{"type":"ImageView","id":"c1","path":"a.png"}""");

        var uses = FactSource.Read("codex", Turn(1, "T1"), looked, Turn(3, "T2"), Command(4, "c1", "cat b.cs"), OutputOf(5, "T2", "c1", "b")).Uses;

        (string?, string?, ToolUseGap)[] expected = [("ImageView", null, ToolUseGap.None), ("exec_command", "b", ToolUseGap.None)];
        await Assert.That(uses.Select(u => (u.Call?.ToolName, u.Result?.Body, u.Gap))).IsEquivalentTo(expected);
    }

    [Test]
    public async Task An_ending_is_of_a_call_of_no_known_turn_when_the_others_are_of_another() {
        var uses = FactSource.Read("codex", Command(1, "c1", "cat a.cs"), Output(2, "c1", "a"), Turn(3, "T2"), Command(4, "c1", "cat b.cs"), Output(5, "c1", "b"), EndedIn(6, "T1", "c1", 2)).Uses;

        await Assert.That(uses.Select(u => (u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo([("a", (int?)2), ("b", null)]);
    }

    [Test]
    public async Task An_ending_that_names_no_turn_is_of_nothing_that_comes_after_the_next_call() {
        var uses = FactSource.Read("codex", Ended(1, "c1", 2, 10), Command(2, "c1", "cat a.cs"), Output(3, "c1", "a"), Output(4, "c1", "b")).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo([(false, "a", null), (true, "b", null), (true, "", (int?)2)]);
    }

    /// It can be of either call, and so is of none.
    [Test]
    public async Task An_ending_that_several_can_have_is_a_result_of_no_call() {
        string[] calls = [CommandOf(1, "T1", "c1", "cat a.cs"), CommandOf(2, "T2", "c1", "cat b.cs")];
        string[] held  = [EndedIn(1, "T1", "c1", 1), EndedIn(2, "T2", "c1", 1)];

        foreach (var before in (string[][])[calls, held]) {
            var uses = FactSource.Read("codex", [.. before, Ended(3, "c1", 2, 10)]).Uses;

            await Assert.That(uses.Where(u => u.Result?.Details?.ExitCode == 2).Select(u => u.Call is null)).IsEquivalentTo([true]);
            await Assert.That(uses.Count).IsEqualTo(3);
        }
    }

    [Test]
    public async Task An_ending_completes_one_output() {
        var uses = FactSource.Read("codex", Turn(1, "T1"), EndedIn(2, "T1", "c1", 2), Output(3, "c1", "a"), Output(4, "c1", "b")).Uses;

        await Assert.That(uses.Select(u => (u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo([("a", (int?)2), ("b", null)]);
    }

    /// The first call takes the output before it, so one that comes after the second call is the second's.
    [Test]
    public async Task Each_of_two_calls_of_one_turn_keeps_its_output_when_the_first_came_before_its_call() {
        var uses = FactSource.Read("codex", Turn(1, "T1"), Output(2, "c1", "a"), Command(3, "c1", "cat a.cs"), Command(4, "c1", "cat b.cs"), Output(5, "c1", "b")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Body))).IsEquivalentTo([((string?)"a.cs", (string?)"a"), ("b.cs", "b")]);
    }

    static string Counted(int second, int tokens) => Line(second, "event_msg", $$"""{"type":"token_count","info":{"last_token_usage":{"input_tokens":{{tokens}} } } }""");

    /// Only what still waits for its other half may make it grow.
    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task What_is_saved_stops_growing_with_calls_that_have_their_output(bool haveOneId, bool allWaitedAtOnce) {
        await Assert.That(Saved(900)).IsLessThan(Saved(300) + 1000);

        int Saved(int turns) {
            var projection = FactProjection.For("codex")!;
            var context    = projection.CreateContext("sess", null);
            var number     = 0;
            var calls      = Enumerable.Range(0, turns).Select(t => Whole(t, $"T{t}", haveOneId ? "c1" : $"c{t}")).ToList();
            foreach (var line in allWaitedAtOnce ? calls.SelectMany(c => c[..2]).Concat(calls.SelectMany(c => c[2..])) : calls.SelectMany(c => c))
                projection.Project(line, ++number, FactSource.Received, context);
            return context.Save().Length;
        }

        static string[] Whole(int number, string turn, string callId) =>
            [CommandOf(1, turn, callId, "ls"), Counted(2, number + 1), OutputOf(3, turn, callId, "a"), EndedIn(4, turn, callId, 2)];
    }

    [Test]
    public async Task Another_output_of_a_turn_does_not_take_how_its_call_ended() {
        var uses = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "cat a.cs"), Output(3, "c1", "a"), Turn(4, "T2"), Command(5, "c1", "cat b.cs"), OutputOf(6, "T1", "c1", "again"), EndedIn(7, "T1", "c1", 2)).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Body, u.Result?.Outcome))).IsEquivalentTo(
            [((string?)"a.cs", (string?)"a", (string?)ToolTerms.Outcome.Failed), ("b.cs", null, null), (null, "again", ToolTerms.Outcome.Unknown)]);
    }

    /// The correction writes the result's block of the vendor's, which must not be the one that says whose the result is.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_result_names_its_call_after_a_correction_too(bool isCalled) {
        var ended = Line(5, "event_msg", """{"type":"exec_command_end","turn_id":"T1","call_id":"c1","exit_code":2,"status":"failed","stderr":"boom"}""");

        var use = FactSource.Read("codex", [Turn(1, "T0"), Command(1, "c1", "ls"), Output(1, "c1", "b"), Turn(2, "T1"), .. isCalled ? (string[])[Command(3, "c1", "make")] : [], Output(4, "c1", "a"), ended]).Uses.Single(u => u.Result?.Body == "a");
        var of  = use.Result!.Extensions;

        await Assert.That((of["kcap_pair"].Fields["call_event_id"].StringValue, of["codex"].Fields["exec"].StructValue.Fields["stderr"].StringValue)).IsEqualTo((isCalled ? use.Key.EventId.ToString() : "", "boom"));
    }

    /// The turn an output names can be one whose call was never recorded, while another call waits under its id.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_output_that_names_another_turn_leaves_the_open_call_waiting(bool isAnswered) {
        var uses = FactSource.Read("codex", [Turn(1, "T2"), Command(2, "c1", "cat b.cs"), OutputOf(3, "T1", "c1", "a"), .. isAnswered ? (string[])[Output(4, "c1", "b")] : []]).Uses;

        await Assert.That(uses.Select(u => (u.Call?.CallId, u.Result?.Body, u.Gap))).IsEquivalentTo([((string?)"c1", isAnswered ? "b" : null, ToolUseGap.None), (null, "a", ToolUseGap.NoCall)]);
    }

    /// Without a turn before it, all that is known of the output is that its own call was not seen.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_output_stays_of_its_turn_however_much_comes_before_the_id_is_used_again(bool turnIsKnown) {
        var uses = FactSource.Read("codex", [
            .. turnIsKnown ? (string[])[Turn(1, "T1")] : [], Output(2, "c1", "a"), EndedIn(2, "T1", "c1", 2),
            .. Enumerable.Range(0, 300).SelectMany(i => (string[])[Command(3, $"other{i}", "ls"), Output(3, $"other{i}", "x")]), Turn(4, "T2"), Command(5, "c1", "cat b.cs"),
        ]).Uses;

        await Assert.That(uses.Single(u => u.Call?.CallId == "c1").Result).IsNull();
        await Assert.That(uses.Single(u => u.Result?.Body == "a").Gap).IsEqualTo(ToolUseGap.NoCall);
    }

    [Test]
    [Arguments("T1")]
    [Arguments("T2")]
    public async Task Two_calls_with_one_id_in_one_turn_are_not_given_what_is_of_either(string turn) {
        var uses = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "cat first.cs"), Output(3, "c1", "first"), Turn(4, turn), Command(5, "c1", "cat a.cs"), Command(6, "c1", "cat b.cs"), OutputOf(7, turn, "c1", "x")).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result?.Body, u.Gap))).IsEquivalentTo(
            [(false, (string?)"first", ToolUseGap.None), (false, null, ToolUseGap.None), (false, null, ToolUseGap.None), (true, "x", ToolUseGap.NoCall)], CollectionOrdering.Matching);
    }

    /// A page can have only one of the two calls, and then the output must not become that one's.
    [Test]
    public async Task An_output_of_one_of_two_waiting_calls_is_given_to_neither_on_any_page() {
        var events = new FactSource(FactProjection.For("codex")!).All([Turn(1, "T1"), Command(2, "c1", "cat a.cs"), Command(3, "c1", "cat b.cs"), Output(4, "c1", "x")]);

        await Assert.That(events.Count).IsEqualTo(3);
        for (var start = 0; start < events.Count; start++)
            await Assert.That(RecordedEvents.ReadPage([.. events.Skip(start)]).Uses.Single(u => u.Result is not null).Call).IsNull().Because($"from event {start}");
    }

    [Test]
    [Arguments(600, false)]
    [Arguments(20, true)]
    public async Task A_call_gets_its_output_however_many_wait_after_it(int others, bool haveItsId) {
        var uses = AfterOthers([CommandOf(1, "T0", "c1", "cat a.cs")], others, i => [CommandOf(2, $"T{i}", haveItsId ? "c1" : $"other{i}", "ls")], OutputOf(3, "T0", "c1", "a"));

        await Assert.That(uses.Count).IsEqualTo(others + 1);
        await Assert.That(uses[0].Result?.Body).IsEqualTo("a");
    }

    /// With the first call forgotten the output would seem to be the second one's, which only a page without the first shows.
    [Test]
    public async Task An_output_stays_of_neither_call_however_many_wait_between_them() {
        var events = new FactSource(FactProjection.For("codex")!, restarts: false).All([
            CommandOf(1, "T1", "c1", "cat a.cs"), .. Enumerable.Range(0, 600).Select(i => CommandOf(2, "T2", $"other{i}", "ls")), CommandOf(3, "T3", "c1", "cat b.cs"), Turn(4, "T4"), Output(5, "c1", "x"),
        ]);

        foreach (var uses in (IReadOnlyList<ToolUse>[])[RecordedEvents.Read([.. events]).Uses, RecordedEvents.ReadPage([.. events.Skip(1)]).Uses])
            await Assert.That(uses.Single(u => u.Result is not null).Call).IsNull();
    }

    [Test]
    [Arguments(300, false)]
    [Arguments(20, true)]
    public async Task An_output_waits_for_its_call_however_much_comes_between(int others, bool haveItsId) {
        var uses = AfterOthers([OutputOf(1, "T0", "c1", "a")], others, i => Answered($"T{i}", haveItsId ? "c1" : $"other{i}"), CommandOf(3, "T0", "c1", "cat a.cs"));

        await Assert.That(uses.Single(u => u.Call?.Operations.SingleOrDefault()?.FileRead?.Path == "a.cs").Result?.Body).IsEqualTo("a");
    }

    static string[] Answered(string turn, string callId) => [CommandOf(2, turn, callId, "ls"), OutputOf(2, turn, callId, "b")];

    /// The last lines read do not have its id any more.
    [Test]
    public async Task What_waits_is_known_when_it_is_delivered_again_much_later() {
        var (command, output) = (CommandOf(1, "T0", "c1", "cat a.cs"), OutputOf(3, "T0", "c1", "a"));

        foreach (var (first, last) in (IReadOnlyList<(string, string)>)[(command, output), (output, command)]) {
            var uses = AfterOthers([first], 300, i => Answered($"T{i}", $"other{i}"), first, last);

            await Assert.That(uses.Single(u => u.Call?.Operations.SingleOrDefault()?.FileRead?.Path == "a.cs").Result?.Body).IsEqualTo("a");
        }
    }

    /// The second ending is of the current turn as far as anything says, and that is another one than the first names.
    [Test]
    public async Task Endings_of_two_turns_stay_apart_while_neither_has_a_call() {
        var uses = FactSource.Read("codex", EndedIn(1, "T1", "c1", 0), Turn(2, "T2"), Ended(3, "c1", 2, 10), CommandOf(4, "T1", "c1", "cat a.cs"), OutputOf(5, "T1", "c1", "a")).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result!.Details?.ExitCode, u.Result.Details?.HasDurationMs == true))).IsEquivalentTo([(false, (int?)0, false), (true, 2, true)]);
    }

    /// The first names no turn, and the source was in the one the second names.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Endings_of_one_turn_are_one_in_either_order(bool namedFirst) {
        string[] endings = [Ended(2, "c1", 2, 10), Patched(3, "T1", "c1")];

        var uses = FactSource.Read("codex", [Turn(1, "T1"), .. namedFirst ? endings.Reverse() : endings, CommandOf(4, "T1", "c1", "make"), OutputOf(5, "T1", "c1", "a")]).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result!.Details?.ExitCode, u.Result.Details?.AppliedChanges is null))).IsEquivalentTo([(false, (int?)2, false)]);
    }

    /// The ending came in the current turn and is of no call that is known, so a call of that turn with the id is still to
    /// come, and the output can be its own.
    [Test]
    public async Task An_output_is_not_given_to_a_call_of_an_earlier_turn_while_an_ending_of_this_one_waits() {
        var uses = FactSource.Read("codex", Turn(1, "T1"), Look(2, "c1"), Turn(3, "T2"), Ended(4, "c1", 2, 10), Output(5, "c1", "out"), Command(6, "c1", "make")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.ToolName, u.Result?.Body, u.Result?.Details?.ExitCode))).IsEquivalentTo(
            [((string?)"view_image", (string?)null, (int?)null), ("exec_command", "out", 2)]);
    }

    /// The ending names no turn and came while the source was in another one than the output is of.
    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task An_output_does_not_take_an_ending_that_came_in_another_turn(bool turnBegins, bool namesTurn) {
        string[] begins = turnBegins ? [Turn(3, "T2")] : [];
        string[] call   = namesTurn ? [OutputOf(4, "T2", "c1", "b"), CommandOf(5, "T2", "c1", "cat b.cs")] : [Output(4, "c1", "b"), Command(5, "c1", "cat b.cs")];
        var uses = FactSource.Read("codex", [Turn(1, "T1"), Ended(2, "c1", 2, 10), .. begins, .. call]).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result?.Body, u.Result?.Details?.ExitCode))).IsEquivalentTo(
            [(false, (string?)"b", (int?)null), (true, "", 2)]);
    }

    [Test]
    public async Task Endings_that_name_no_turn_stay_apart_when_the_source_was_in_two() {
        var uses = FactSource.Read("codex", Turn(1, "T1"), Ended(2, "c1", 2, 10), Turn(3, "T2"), Ended(4, "c1", 1, 20)).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result!.Details?.ExitCode))).IsEquivalentTo([(true, (int?)2), (true, 1)]);
    }

    /// It was asked before all of them, and got its output after them.
    [Test]
    public async Task A_late_ending_finds_the_call_that_got_its_output_last() {
        var uses = AfterOthers([CommandOf(1, "T0", "c1", "cat a.cs")], 20, i => Answered($"T{i}", "c1"), OutputOf(3, "T0", "c1", "a"), EndedIn(4, "T0", "c1", 2));

        await Assert.That(uses[0].Result!.Details?.ExitCode).IsEqualTo(2);
    }

    /// Its id was used before all the others too.
    [Test]
    public async Task A_late_ending_finds_the_item_that_was_written_last() {
        var uses = AfterOthers(
            [CompletedCommand(1, "T0", "c1", 2)], 255, i => Answered($"T{i}", $"other{i}"),
            [Turn(3, "T900"), CompletedCommand(4, "T900", "c1", 2), .. Answered("T900", "other900"), Ended(5, "c1", 2, 10)]);

        await Assert.That(uses.Single(u => u.Result?.Details?.HasDurationMs == true).Call?.CallId).IsEqualTo("c1");
    }

    /// The call with its id that is known by then is another one.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_ending_delivered_again_much_later_ends_no_other_call(bool wasOfACall) {
        var ending = Ended(1, "c1", 2, 10);
        string[] lines = [
            .. wasOfACall ? (string[])[Command(0, "c1", "cat a.cs"), ending, Output(2, "c1", "a"), Turn(3, "T2")] : [ending],
            Command(4, "c1", "cat b.cs"), Output(5, "c1", "b"), .. Enumerable.Range(1, 200).SelectMany(i => Answered($"T{i}", $"other{i}")),
        ];

        await Assert.That(Facts([.. lines, ending])).IsEquivalentTo(Facts(lines), CollectionOrdering.Matching);
    }

    static List<string> Facts(string[] lines, bool restarts = false) => [.. new FactSource(FactProjection.For("codex")!, restarts: restarts).All(lines).Select(e => $"{e.EventId} {e.Payload}")];

    /// Others with its id that still wait are not among the calls a bound may drop it for.
    [Test]
    public async Task A_late_ending_finds_its_call_while_many_others_wait_with_its_id() {
        var uses = AfterOthers([], 20, i => [CommandOf(1, $"T{i}", "c1", "ls")], OutputOf(2, "T1", "c1", "a"), CommandOf(3, "T21", "c1", "ls"), EndedIn(4, "T1", "c1", 2));

        await Assert.That(uses.Single(u => u.Result is not null).Result!.Details?.ExitCode).IsEqualTo(2);
    }

    [Test]
    [Arguments(300, false)]
    [Arguments(20, true)]
    public async Task How_a_call_ended_waits_for_it_however_much_comes_between(int others, bool haveItsId) {
        var uses = AfterOthers(
            [EndedIn(1, "T0", "c1", 2)], others, i => [EndedIn(2, $"T{i}", haveItsId ? "c1" : $"other{i}", 1)], CommandOf(3, "T0", "c1", "cat a.cs"), OutputOf(4, "T0", "c1", "a"));

        await Assert.That(uses.Single(u => u.Call is not null).Result?.Details?.ExitCode).IsEqualTo(2);
    }

    [Test]
    public async Task An_ending_that_nothing_came_for_is_a_result_of_no_call_once_the_source_ends() {
        var projection = FactProjection.For("codex")!;
        var context    = projection.CreateContext("sess", null);
        var ending     = Line(1, "event_msg", """{"type":"exec_command_end","turn_id":"T1","call_id":"c1","exit_code":2,"status":"failed","stderr":"boom"}""");
        IReadOnlyList<CanonicalEvent> events = [.. projection.Project(ending, 1, FactSource.Received, context).Events, .. projection.Finish(context)];

        var use = RecordedEvents.Read([.. events]).Uses.Single();
        await Assert.That((use.Call, use.Result!.Outcome, use.Result.Details.ExitCode)).IsEqualTo((null, ToolTerms.Outcome.Failed, 2));
        await Assert.That(events.Single().Payload.ToString()).Contains("boom");
        // Its text is in the history now, which is where it can be deleted.
        await Assert.That(context.Save()).DoesNotContain("boom");
        await Assert.That(projection.Finish(context)).IsEmpty();
    }

    static IReadOnlyList<ToolUse> AfterOthers(string[] first, int others, Func<int, string[]> other, params string[] last) =>
        RecordedEvents.Read([.. new FactSource(FactProjection.For("codex")!, restarts: false).All([.. first, .. Enumerable.Range(1, others).SelectMany(other), .. last])]).Uses;

    static string Patched(int second, string callId) => Patched(second, "T1", callId);

    static string Patched(int second, string turn, string callId) =>
        Line(second, "event_msg", $$$"""{"type":"patch_apply_end","turn_id":"{{{turn}}}","call_id":"{{{callId}}}","success":true,"changes":{"a.cs":{"type":"add","content":"a"}} }""");

    static string Look(int second, string callId) =>
        Line(second, "response_item", $$"""{"type":"function_call","name":"view_image","arguments":"{\"path\":\"a.png\"}","call_id":"{{callId}}"}""");

    /// The patch's own call was never recorded, so what it changed is not what another tool with its id did.
    [Test]
    public async Task What_ended_before_a_call_of_another_kind_is_not_how_that_call_ended() {
        var uses = FactSource.Read("codex", Turn(1, "T1"), Patched(2, "c1"), Look(3, "c1"), Output(4, "c1", "shown")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.ToolName, u.Result!.Body, u.Result.Outcome, u.Result.Details?.AppliedChanges is null))).IsEquivalentTo(
            [((string?)"view_image", "shown", (string?)ToolTerms.Outcome.Unknown, true), (null, "", ToolTerms.Outcome.Succeeded, false)]);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task An_output_that_ended_as_another_kind_does_not_answer_the_call_after_it(bool isUsedBefore, bool isAnswered) {
        string[] before = isUsedBefore ? [Turn(0, "T0"), Command(0, "c1", "cat a.cs"), Output(0, "c1", "a")] : [];

        foreach (var patch in (string[][])[[Patched(2, "c1"), Output(3, "c1", "patched")], [Output(2, "c1", "patched"), Patched(3, "c1")]]) {
            var uses = FactSource.Read("codex", [.. before, Turn(1, "T1"), .. patch, Look(4, "c1"), .. isAnswered ? (string[])[Output(5, "c1", "shown")] : [], Patched(6, "c1")]).Uses;

            await Assert.That(uses.Skip(isUsedBefore ? 1 : 0).Select(u => (u.Call?.ToolName, u.Result?.Body, u.Result?.Details?.AppliedChanges?.Items.Count, u.Gap))).IsEquivalentTo(
                [((string?)null, (string?)"patched", (int?)1, ToolUseGap.NoCall), ("view_image", isAnswered ? "shown" : null, null, ToolUseGap.None)], CollectionOrdering.Matching);
        }
    }

    /// The first record of T1 tells the turn its call did not, so an ending of another turn is not of that call.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_call_is_of_the_turn_a_later_record_of_it_names(bool isEnding) {
        var uses = FactSource.Read("codex",
            Command(1, "c1", "cat a.cs"), isEnding ? EndedIn(2, "T1", "c1", 0) : OutputOf(2, "T1", "c1", @"Process exited with code 0\nOutput:\na"),
            EndedIn(3, "T2", "c1", 2), CommandOf(4, "T2", "c1", "cat b.cs"), OutputOf(5, "T2", "c1", "b")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Details?.ExitCode))).IsEquivalentTo([((string?)"a.cs", (int?)0), ("b.cs", 2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_output_that_names_no_turn_answers_the_call_of_the_current_one() {
        var uses = FactSource.Read("codex",
            Turn(1, "T1"), Command(2, "c1", "cat a.cs"), CommandOf(3, "T2", "c1", "cat b.cs"),
            Output(4, "c1", @"Process exited with code 2\nOutput:\na"), OutputOf(5, "T2", "c1", @"Process exited with code 0\nOutput:\nb")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Details?.ExitCode))).IsEquivalentTo([((string?)"a.cs", (int?)2), ("b.cs", 0)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_record_that_names_no_turn_is_of_neither_call_when_both_are_of_another() {
        string[] calls = [Turn(1, "T1"), Command(2, "c1", "cat a.cs"), CommandOf(3, "T2", "c1", "cat b.cs"), Turn(4, "T3")];

        var answered = FactSource.Read("codex", [.. calls, Output(5, "c1", "a"), OutputOf(6, "T2", "c1", "b")]).Uses;
        (string?, string?)[] expected = [("a.cs", null), ("b.cs", "b"), (null, "a")];
        await Assert.That(answered.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Body))).IsEquivalentTo(expected);

        var ended = FactSource.Read("codex", [.. calls, Ended(5, "c1", 2, 10), OutputOf(6, "T1", "c1", "a"), OutputOf(7, "T2", "c1", "b"), Output(8, "c1", "c")]).Uses;
        await Assert.That(ended.Select(u => (u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo([("a", null), ("b", null), ("c", null), ("", (int?)2)]);
    }

    [Test]
    public async Task An_ending_of_a_turn_is_of_neither_of_two_calls_of_no_known_turn() {
        var uses = FactSource.Read("codex",
            Command(1, "c1", "cat a.cs"), Output(2, "c1", "a"), Command(3, "c1", "cat b.cs"), Output(4, "c1", "b"), EndedIn(5, "T1", "c1", 2)).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo([(false, "a", null), (false, "b", null), (true, "", (int?)2)]);
    }

    [Test]
    public async Task An_output_of_no_known_turn_has_neither_of_two_endings() {
        var uses = FactSource.Read("codex", EndedIn(1, "T1", "c1", 0), EndedIn(2, "T2", "c1", 2), Output(3, "c1", "a")).Uses;

        await Assert.That(uses.Select(u => (u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo([("a", null), ("", (int?)0), ("", 2)]);
    }

    [Test]
    public async Task A_call_only_an_item_recorded_has_its_result_while_another_with_its_id_waits() {
        var item = Completed(2, "T2", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"completed","aggregated_output":"text"}""");

        var uses = FactSource.Read("codex", CommandOf(1, "T1", "c1", "cat a.cs"), item).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Arguments.Fields.ContainsKey("cmd"), u.Result?.Body, u.Gap))).IsEquivalentTo(
            [((bool?)true, (string?)null, ToolUseGap.None), (false, "text", ToolUseGap.None)], CollectionOrdering.Matching);
    }

    /// The item says the command completed, and its ending that it failed.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_ending_corrects_the_result_of_a_call_only_an_item_recorded(bool isEarly) {
        var item = Completed(2, "T1", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"completed","aggregated_output":"text"}""");

        var use = FactSource.Read("codex", [Turn(1, "T1"), .. isEarly ? (string[])[EndedIn(1, "T1", "c1", 2), item] : [item, EndedIn(3, "T1", "c1", 2)]]).Uses.Single();

        await Assert.That((use.Result?.Body, use.Result?.Outcome, use.Result?.Details?.ExitCode)).IsEqualTo(("text", "failed", 2));
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    public async Task An_item_that_names_no_turn_is_of_the_current_one(bool firstNamesIt, bool secondNamesIt) {
        var uses = FactSource.Read("codex", Turn(1, "T1"), Ran(2, firstNamesIt ? "T1" : null, "a", 0), Turn(3, "T2"), Ran(4, secondNamesIt ? "T2" : null, "b", 2)).Uses;

        await Assert.That(uses.Select(u => (u.Call?.ToolName, u.Result?.Body, u.Result?.Details?.ExitCode))).IsEquivalentTo(
            [((string?)"CommandExecution", (string?)"a", (int?)0), ("CommandExecution", "b", 2)], CollectionOrdering.Matching);

        static string Ran(int second, string? turn, string output, int exitCode) => Line(second, "event_msg",
            $$"""{"type":"item_completed",{{(turn is null ? "" : $"\"turn_id\":\"{turn}\",")}}"item":{"type":"CommandExecution","id":"c1","command":["cat"],"status":"{{(exitCode == 0 ? "completed" : "failed")}}","aggregated_output":"{{output}}","exit_code":{{exitCode}} } }""");
    }

    /// An ending of the current turn waits for a call with that id, so what comes there for the id is that call's and not
    /// an earlier turn's.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_record_that_names_no_turn_is_of_the_call_the_current_turn_waits_for(bool isAnswered) {
        string[] before = [Turn(1, "T1"), Command(2, "c1", "cat a.cs"), .. isAnswered ? (string[])[Output(3, "c1", "a")] : [], Turn(4, "T2"), Patched(5, "T2", "c1")];

        var ended = FactSource.Read("codex", [.. before, Ended(6, "c1", 2, 10), CommandOf(7, "T2", "c1", "cat b.cs"), OutputOf(8, "T2", "c1", "b")]).Uses;
        await Assert.That(ended.Select(u => (u.Result?.Body, u.Result?.Details?.HasExitCode == true))).IsEquivalentTo([(isAnswered ? "a" : null, false), ("b", true)], CollectionOrdering.Matching);

        var answered = FactSource.Read("codex", [.. before, Output(6, "c1", "b"), CommandOf(7, "T2", "c1", "cat b.cs")]).Uses;
        await Assert.That(answered.Select(u => (u.Result?.Body, u.Result?.Details?.AppliedChanges is null))).IsEquivalentTo([(isAnswered ? "a" : null, true), ("b", false)], CollectionOrdering.Matching);
    }

    /// Nothing says which of the two is the call's.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_call_takes_neither_of_two_outputs_that_came_before_it(bool isFailedFirst) {
        string[] outputs = [Output(2, "c1", @"Process exited with code 0\nOutput:\na"), Output(3, "c1", @"Process exited with code 2\nOutput:\nb")];

        var uses = FactSource.Read("codex", [Turn(1, "T1"), .. isFailedFirst ? outputs.Reverse() : outputs, Command(4, "c1", "cat a.cs")]).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result is null, u.Gap))).IsEquivalentTo([(true, false, ToolUseGap.NoCall), (true, false, ToolUseGap.NoCall), (false, true, ToolUseGap.None)]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_ending_that_names_no_turn_adds_to_the_one_of_the_current_turn(bool isCurrent) {
        string[] endings = [EndedIn(2, "T1", "c1", 0), EndedIn(3, "T2", "c1", 0), Ended(4, "c1", 2, 10)];
        string[] calls   = [OutputOf(5, "T3", "c1", "c"), CommandOf(5, "T1", "c1", "cat a.cs"), OutputOf(6, "T1", "c1", "a"), CommandOf(7, "T2", "c1", "cat b.cs"), OutputOf(8, "T2", "c1", "b")];

        var uses = FactSource.Read("codex", [.. isCurrent ? (string[])[Turn(1, "T1")] : [], .. endings, .. calls]).Uses;

        (string, int?)[] expected = isCurrent ? [("c", null), ("a", 2), ("b", 0)] : [("", 2), ("c", null), ("a", 0), ("b", 0)];
        await Assert.That(uses.Select(u => (u.Result!.Body, u.Result.Details?.ExitCode))).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// A line written twice is one record. Read as two, its copy can end another call, or open a response that takes the
    /// charge of the next one.
    [Test]
    public async Task A_line_written_twice_changes_nothing() {
        string[] lines = [
            Turn(1, "T1"), Output(2, "c1", "early"), Command(3, "c1", "cat a.cs"), Counted(4, 10), Command(5, "c1", "cat b.cs"), Counted(6, 20),
            Ended(7, "c1", 2, 10), Output(8, "c1", "no"), CompletedCommand(9, "T1", "c2", 3), Turn(10, "T2"), Command(11, "c1", "cat c.cs"), Counted(12, 30),
            Output(13, "c1", @"Process exited with code 0\nOutput:\nc"), EndedIn(14, "T1", "c1", 2),
        ];
        var once = Facts(lines, restarts: true);

        for (var line = 0; line < lines.Length; line++)
            for (var after = line; after < lines.Length; after++)
                await Assert.That(Facts([.. lines[..(after + 1)], lines[line], .. lines[(after + 1)..]], restarts: true)).IsEquivalentTo(once, CollectionOrdering.Matching).Because($"line {line} is there again after line {after}");
    }

    /// Each copy is compared with the last lines read, and is one of them itself.
    [Test]
    public async Task A_line_written_again_and_again_is_one_record() {
        var lines = new List<string> { Output(0, "c1", "once") };
        for (var line = 1; line <= 600; line++) lines.Add(line % 200 == 0 ? lines[0] : Output(line % 60, $"other{line}", ""));

        await Assert.That(new FactSource(FactProjection.For("codex")!).All(lines).Count(e => e.Payload is ToolResultReceived { Result: "once" })).IsEqualTo(1);
    }

    /// With no id there is nothing to find a call by, and a reader refuses a reference beside it.
    [Test]
    public async Task Records_with_no_call_id_name_no_other() {
        string[] lines = [Output(1, "", "a"), Command(2, "", "cat a.cs"), Output(3, "", "b"), Command(4, "", "cat b.cs"), Output(5, "", "c")];

        foreach (var evt in new FactSource(FactProjection.For("codex")!).All(lines))
            await Assert.That((evt.Payload.ToString()!.Contains("kcap_pair"), ToolFactCheck.Fault(evt.Payload, evt.EventId))).IsEqualTo((false, null));
        await Assert.That(FactSource.Read("codex", lines).Uses.Select(u => u.Gap).Distinct()).IsEquivalentTo([ToolUseGap.NoCallId]);
    }

    /// Codex makes the change itself when a command is a patch, and then records both endings.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_output_that_ended_as_a_command_and_a_patch_is_of_a_command(bool isCalled) {
        foreach (var endings in (string[][])[[Patched(3, "c1"), EndedIn(4, "T1", "c1", 2)], [EndedIn(3, "T1", "c1", 2), Patched(4, "c1")]]) {
            var use = FactSource.Read("codex", [Turn(1, "T1"), Output(2, "c1", "patched"), .. endings, .. isCalled ? (string[])[Command(5, "c1", "apply_patch")] : []]).Uses.Single();

            await Assert.That((use.Call?.ToolName, use.Result?.Details?.ExitCode, use.Result?.Details?.AppliedChanges?.Items.Count)).IsEqualTo((isCalled ? "exec_command" : null, 2, 1));
        }
    }

    [Test]
    public async Task Endings_of_two_kinds_are_not_both_of_the_output_after_them() {
        var tool = Line(3, "event_msg", """{"type":"exec_command_end","turn_id":"T1","call_id":"c1","exit_code":2,"status":"failed"}""");
        var look = Completed(2, "T1", """{"type":"McpToolCall","id":"c1","server":"issues","tool":"get","arguments":{},"status":"completed"}""");

        var uses = FactSource.Read("codex", Turn(1, "T1"), Output(1, "c1", "a"), tool, look).Uses;

        await Assert.That(uses.Select(u => (u.Call?.ToolName, u.Result?.Details?.ExitCode))).IsEquivalentTo([((string?)null, (int?)2), ("get", null)]);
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
    public async Task A_call_that_ended_without_an_output_does_not_share_the_output_of_the_next() {
        var uses = FactSource.Read("codex", Command(1, "c1", "cat a.cs"), Ended(2, "c1", 2, 10), Command(3, "c1", "cat b.cs"), Output(4, "c1", "b")).Uses;

        await Assert.That(uses.Select(u => (u.Call?.Operations.Single().FileRead.Path, u.Result?.Body, u.Result?.Details?.ExitCode))).IsEquivalentTo([((string?)"a.cs", (string?)"", (int?)2), ("b.cs", "b", null)]);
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

    /// What was refused made no other end, whatever else is recorded of it.
    [Test]
    public async Task A_refusal_stands_in_any_order() {
        string[] lines = [
            Line(2, "event_msg", """{"type":"exec_command_end","turn_id":"T1","call_id":"c1","status":"declined"}"""),
            Line(3, "event_msg", """{"type":"patch_apply_end","turn_id":"T1","call_id":"c1","success":false}"""),
            EndedIn(4, "T1", "c1", 2),
            Completed(5, "T1", """{"type":"CommandExecution","id":"c1","command":["make"],"status":"cancelled"}"""),
            Output(6, "c1", "no"),
        ];

        foreach (var order in Orders(lines)) {
            await Assert.That(FactSource.Read("codex", [Turn(0, "T1"), Command(1, "c1", "make"), .. order]).Uses.Single().Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Denied)
                .Because(string.Join(", ", order.Select(l => Array.IndexOf(lines, l))));
        }
    }

    [Test]
    public async Task An_ending_that_says_what_the_output_said_corrects_nothing() {
        var events = new FactSource(FactProjection.For("codex")!).All([Turn(0, "T1"), Command(1, "c1", "make"), Output(2, "c1", @"Process exited with code 2\nOutput:\nno"), EndedIn(3, "T1", "c1", 2)]);

        await Assert.That(events.Count(e => e.EventType == CanonicalEventTypes.ToolResultReceived)).IsEqualTo(1);
        await Assert.That(events.Any(e => e.EventType == CanonicalEventTypes.ToolResultAmended)).IsFalse();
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
