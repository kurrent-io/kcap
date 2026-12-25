using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;
using TUnit.Assertions.Enums;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Claude;

public class ClaudeFactsTests {
    static string Uuid(int n) => $"8d6b1c8e-2f0a-4b1c-9a57-{n:000000000000}";

    static string Assistant(int n, string messageId, int output, string block) =>
        $$$"""{"type":"assistant","uuid":"{{{Uuid(n)}}}","sessionId":"s","timestamp":"2026-12-15T12:00:{{{n:00}}}Z","message":{"id":"{{{messageId}}}","role":"assistant","model":"claude","usage":{"input_tokens":10,"output_tokens":{{{output}}}},"content":[{{{block}}}]}}""";

    static string Call(int n, string messageId, string callId, string name = "Read", string input = """{"file_path":"a.cs"}""", int output = 5) =>
        Assistant(n, messageId, output, $$"""{"type":"tool_use","id":"{{callId}}","name":"{{name}}","input":{{input}}}""");

    static string Result(int n, string blocks, string? report = null) =>
        $$$"""{"type":"user","uuid":"{{{Uuid(n)}}}","sessionId":"s","timestamp":"2026-12-15T12:00:{{{n:00}}}Z"{{{(report is null ? "" : $",\"toolUseResult\":{report}")}}},"message":{"role":"user","content":[{{{blocks}}}]}}""";

    static string Block(string callId, string content, bool isError = false) =>
        $$"""{"type":"tool_result","tool_use_id":"{{callId}}","content":"{{content}}","is_error":{{(isError ? "true" : "false")}}}""";

    [Test]
    public async Task A_response_is_charged_once_though_results_are_written_between_its_blocks() {
        var history = FactSource.Read("claude",
            Call(1, "m1", "t1"), Result(2, Block("t1", "one")), Call(3, "m1", "t2"), Result(4, Block("t2", "two")), Call(5, "m2", "t3"));

        await Assert.That(history.Uses.Count).IsEqualTo(3);
        await Assert.That(history.Charges.Select(c => (c.Charged, c.Echoes.Count))).IsEquivalentTo([((Guid?)Guid.Parse(Uuid(1)), 1), (Guid.Parse(Uuid(5)), 0)]);
    }

    /// Each line repeats the response's count so far, and the last is the whole of it.
    [Test]
    public async Task The_charge_is_what_the_last_block_reports() {
        var history = FactSource.Read("claude", Call(1, "m1", "t1", output: 2), Call(2, "m1", "t2", output: 90));

        await Assert.That(history.Charges.Single().Usage.OutputTokens).IsEqualTo(90L);
    }

    /// Claude Code writes earlier records again when it compacts.
    [Test]
    public async Task A_record_written_twice_is_one_target_of_its_charge() {
        var line = Call(1, "m1", "t1");

        await Assert.That(FactSource.Read("claude", line, line, Call(2, "m1", "t2")).Charges.Select(c => (c.Charged, c.Echoes.Count))).IsEquivalentTo([((Guid?)Guid.Parse(Uuid(1)), 1)]);
    }

    /// An earlier block written again reports less than the response's last one.
    [Test]
    public async Task A_block_written_again_leaves_the_charge_as_the_last_block_reported_it() {
        var first = Call(1, "m1", "t1", output: 2);

        await Assert.That(FactSource.Read("claude", first, Call(2, "m1", "t2", output: 90), first).Charges.Single().Usage.OutputTokens).IsEqualTo(90L);
    }

    /// Claude Code writes earlier records again when it compacts, long after their response ended.
    [Test]
    public async Task A_block_written_again_after_many_responses_is_not_charged_again() {
        string[] lines = [Call(1, "m1", "t1"), Call(2, "m1", "t2"), .. Enumerable.Range(3, 40).Select(i => Call(i, $"m{i}", $"c{i}")), Call(2, "m1", "t2")];

        await Assert.That(FactSource.Read("claude", lines).Charges.Count).IsEqualTo(41);
    }

    /// A server refuses a batch with two copies of an event that differ.
    [Test]
    public async Task A_result_written_twice_is_the_same_event_both_times() {
        var result = Result(2, Block("t1", @"Exit code 3\nboom", isError: true));
        var copies = new FactSource(FactProjection.For("claude")!).All([Call(1, "m1", "t1", "Bash", """{"command":"make"}"""), result, result])
            .Where(e => e.Payload is Kurrent.Agent.Schema.Events.ToolResultReceived).ToList();

        await Assert.That(copies.Count).IsEqualTo(2);
        await Assert.That(copies[1].Payload).IsEqualTo(copies[0].Payload);
        await Assert.That(((Kurrent.Agent.Schema.Events.ToolResultReceived)copies[1].Payload).Details?.ExitCode).IsEqualTo(3);
    }

    /// Claude Code writes a call and its result again when it compacts. The copies are the same events, and open no call.
    [Test]
    public async Task A_pair_written_again_leaves_no_call_open() {
        var projection = FactProjection.For("claude")!;
        var context    = projection.CreateContext("s", null);
        var calls      = new List<CanonicalEvent>();
        var number     = 0;
        foreach (var line in (string[])[Call(1, "m1", "t1"), Result(2, Block("t1", "one")), Call(1, "m1", "t1"), Result(2, Block("t1", "one"))]) {
            calls.AddRange(projection.Project(line, ++number, FactSource.Received, context).Events.Where(e => e.Payload is Kurrent.Agent.Schema.Events.AssistantToolCallsGenerated));
            context = projection.Restore("s", null, context.Save())!;
        }

        await Assert.That(calls[1].Payload).IsEqualTo(calls[0].Payload);
        await Assert.That(JsonElement.Parse(context.Save()).TryGetProperty("open_calls", out _)).IsFalse();
    }

    /// A copy of an earlier call leaves a later call with its id the tool that call names.
    [Test]
    public async Task A_call_written_again_leaves_a_later_call_with_its_id_its_tool() {
        var make    = Call(1, "m1", "c1", "Bash", """{"command":"make"}""");
        var results = new FactSource(FactProjection.For("claude")!).All([make, Result(2, Block("c1", "Exit code 2", isError: true)), Call(3, "m2", "c1"), make, Result(4, Block("c1", "Exit code 3", isError: true))])
            .Select(e => e.Payload).OfType<Kurrent.Agent.Schema.Events.ToolResultReceived>().ToList();

        await Assert.That(results.Select(r => r.Details?.HasExitCode == true)).IsEquivalentTo([true, false], CollectionOrdering.Matching);
    }

    /// A model can add an argument the tool does not take. The event still has to be one a server admits.
    [Test]
    public async Task A_call_with_two_commands_asks_for_neither() {
        var facts = new FactSource(FactProjection.For("claude")!).All([Call(1, "m1", "t1", "Bash", """{"command":"cat a.cs","cmd":"rm a.cs"}""")]);
        var call  = facts.Select(f => f.Payload).OfType<Kurrent.Agent.Schema.Events.AssistantToolCallsGenerated>().Single();

        await Assert.That(ToolFactCheck.Fault(call, Guid.NewGuid())).IsNull();
        await Assert.That((call.ToolCalls[0].ToolKind, call.ToolCalls[0].Operations.Count, call.ToolCalls[0].Invocation.Partial)).IsEqualTo((AcpToolKind.Execute, 0, true));
    }

    [Test]
    [Arguments("""{"prompt":"go"}""", ToolTerms.AgentAction.Spawn, null)]
    [Arguments("""{"prompt":"go","resume":""}""", ToolTerms.AgentAction.Spawn, null)]
    [Arguments("""{"prompt":"go","resume":"a1b2"}""", ToolTerms.AgentAction.Resume, "a1b2")]
    public async Task An_agent_call_that_names_an_agent_resumes_it(string input, string action, string? agent) {
        foreach (var name in (string[])["Task", "Agent"]) {
            var asked = FactSource.Read("claude", Call(1, "m1", "t1", name, input)).Uses.Single().Call!.Operations.Single().Agent;

            await Assert.That((asked.Action, asked.AgentIds.SingleOrDefault())).IsEqualTo((action, agent));
        }
    }

    [Test]
    [Arguments("The user doesn't want to proceed with this tool use. The tool use was rejected.", null, ToolTerms.Outcome.Denied)]
    [Arguments("Permission for this action was denied by the Claude Code auto mode classifier. Reason: risky", null, ToolTerms.Outcome.Denied)]
    [Arguments("Permission denied by hook", null, ToolTerms.Outcome.Denied)]
    [Arguments("refused", "\"Error: Permission denied by hook\"", ToolTerms.Outcome.Denied)]
    [Arguments("[Request interrupted by user for tool use]", null, ToolTerms.Outcome.Cancelled)]
    [Arguments("<tool_use_error>Cancelled: parallel tool call Bash errored</tool_use_error>", null, ToolTerms.Outcome.Cancelled)]
    [Arguments(@"Exit code 3\nboom", null, ToolTerms.Outcome.Failed)]
    public async Task An_error_says_whether_it_ran(string body, string? report, string outcome) {
        var result = FactSource.Read("claude", Call(1, "m1", "t1", "Bash", """{"command":"make"}"""), Result(2, Block("t1", body, isError: true), report)).Uses.Single().Result!;

        int? exitCode = result.Details is { HasExitCode: true } details ? details.ExitCode : null;

        await Assert.That(result.Outcome).IsEqualTo(outcome);
        await Assert.That(exitCode).IsEqualTo(outcome == ToolTerms.Outcome.Failed ? 3 : null);
    }

    [Test]
    public async Task A_failed_command_can_still_have_changed_a_file() {
        var use = FactSource.Read("claude",
            Call(1, "m1", "t1", "Bash", """{"command":"cat a.cs | tee copy"}"""),
            Result(2, Block("t1", @"Exit code 1\nno space", isError: true), """{"stdout":"","stderr":"no space","bashEditDiff":{"files":[{"filePath":"copy"}]}}""")).Uses.Single();

        await Assert.That(use.Call!.ToolKind).IsEqualTo(AcpToolKind.Execute);
        await Assert.That(use.Call.Operations.Select(o => o.ToolKind)).IsEquivalentTo([AcpToolKind.Read, AcpToolKind.Edit]);
        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
        await Assert.That(use.Result.Details!.AppliedChanges.Items.Single().Path).IsEqualTo("copy");
    }

    /// The line has one report and does not say which of its results it describes.
    [Test]
    public async Task A_report_on_a_line_with_two_results_describes_neither() {
        var uses = FactSource.Read("claude",
            Call(1, "m1", "t1", "Edit", """{"file_path":"a.cs","old_string":"a","new_string":"b"}"""), Call(2, "m1", "t2", "Edit", """{"file_path":"b.cs","old_string":"a","new_string":"b"}"""),
            Result(3, Block("t1", "ok") + "," + Block("t2", "ok"), """{"filePath":"a.cs"}""")).Uses;

        await Assert.That(uses.Count(u => u.Result!.Details?.AppliedChanges is not null)).IsEqualTo(0);
    }

    [Test]
    public async Task A_command_that_goes_on_in_the_background_has_no_outcome_yet() {
        var use = FactSource.Read("claude",
            Call(1, "m1", "t1", "Bash", """{"command":"make","run_in_background":true}"""),
            Result(2, Block("t1", "Command running in background with ID: b1."), """{"backgroundTaskId":"b1"}""")).Uses.Single();

        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Unknown);
    }

    /// Only the call names the tool, and only a command's result has an exit code.
    [Test]
    public async Task A_call_keeps_its_tool_however_many_wait_after_it() {
        string[] lines = [
            Call(1, "m1", "c1", "Bash", """{"command":"make"}"""), .. Enumerable.Range(2, 600).Select(i => Call(i, $"m{i}", $"c{i}")), Result(700, Block("c1", "Exit code 2", isError: true)),
        ];
        var uses = RecordedEvents.Read([.. new FactSource(FactProjection.For("claude")!, restarts: false).All(lines)]).Uses;

        await Assert.That(uses[0].Result!.Details?.ExitCode).IsEqualTo(2);
    }
}
