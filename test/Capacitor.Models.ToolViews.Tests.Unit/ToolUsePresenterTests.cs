using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using TUnit.Assertions.Enums;
using static Capacitor.Tests.Helpers.RecordedEvents;

namespace Capacitor.Models.ToolViews.Tests.Unit;

public class ToolUsePresenterTests {
    const string Cat      = """{"call_id":"c1","tool_name":"Bash","arguments":{"command":"cat a.cs"},"tool_kind":"read","invocation":{"via":"shell","inputs":[{"role":"command","argument_pointer":"/command"}]},"operations":[{"tool_kind":"read","file_read":{"path":"a.cs"}}]}""";
    const string ReadFile = """{"call_id":"c1","tool_name":"Read","arguments":{"file_path":"a.cs"},"tool_kind":"read","invocation":{"via":"native"},"operations":[{"tool_kind":"read","file_read":{"path":"a.cs","first_line":10,"limit":5}}]}""";
    const string Patch    = """{"call_id":"c1","tool_name":"apply_patch","arguments":{"input":"patch"},"tool_kind":"edit","invocation":{"via":"native","inputs":[{"role":"patch","argument_pointer":"/input"}]},"operations":[{"tool_kind":"edit","file_change":{"op":"edit","path":"a.cs"}},{"tool_kind":"move","file_change":{"op":"move","path":"b.cs","to":"c.cs"}}]}""";

    static ToolView Row(string call, params CanonicalEvent[] then) => Row(SourceEnd.Open, call, then);

    static ToolView Row(SourceEnd end, string call, params CanonicalEvent[] then) => ToolUsePresenter.Present(Read(end, [Call("call", [call]), .. then]).Uses[0]);

    static List<ToolView> Example(string scenario) => [.. DesignExample(scenario).Uses.Select(u => ToolUsePresenter.Present(u))];

    const string One = """{"op":"edit","path":"a.cs"}""";

    /// The patch asks to change two files, and the result lists <paramref name="changes"/> when they are given.
    static ToolView Patched(string outcome, string? changes) =>
        Row(Patch, Event("result", CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"c1","outcome":"{{outcome}}"{{(changes is null ? "" : $",\"details\":{{\"applied_changes\":{{\"items\":[{changes}]}}}}")}}}"""));

    static ToolSection? Section(ToolView view, ToolSectionKind kind) => view.Sections.SingleOrDefault(s => s.Kind == kind);

    static IEnumerable<string> Texts(ToolView view, ToolSectionKind kind) => Section(view, kind)?.Previews.Select(p => p.Text) ?? [];

    [Test]
    [Arguments("succeeded", "Read a.cs")]
    [Arguments("failed", "Read failed · a.cs")]
    [Arguments("denied", "Read denied · a.cs")]
    [Arguments("cancelled", "Read cancelled · a.cs")]
    [Arguments("unknown", "Read a.cs · outcome unknown")]
    [Arguments("skipped", "Read a.cs · outcome: skipped")]
    public async Task A_row_says_how_the_call_ended(string outcome, string title) =>
        await Assert.That(Row(ReadFile, Result("result", "c1", outcome)).Title).IsEqualTo(title);

    [Test]
    [Arguments(SourceEnd.Open, "Reading a.cs")]
    [Arguments(SourceEnd.Ended, "Read a.cs · No final result recorded")]
    [Arguments(SourceEnd.Cut, "Read a.cs · Result unavailable")]
    public async Task A_row_with_no_result_never_reads_as_a_success(SourceEnd end, string title) {
        var row = Row(end, ReadFile);

        await Assert.That(row.Title).IsEqualTo(title);
        await Assert.That(row.State).IsNotEqualTo(ToolRowState.Succeeded);
    }

    [Test]
    public async Task A_shell_read_and_a_native_read_are_the_same_row_but_for_the_mechanism() {
        var shell  = Row(Cat, Result("result", "c1"));
        var native = Row(ReadFile, Result("result", "c1"));

        await Assert.That(shell.Title).IsEqualTo("Read a.cs · shell");
        await Assert.That((shell.Category, shell.Verb, shell.Target)).IsEqualTo((native.Category, native.Verb, native.Target));
        await Assert.That(ToolUsePresenter.Summarize([shell, native])).IsEqualTo("Read a file");
        await Assert.That(Texts(native, ToolSectionKind.Operations).Single()).IsEqualTo("a.cs:10-14");
    }

    [Test]
    public async Task A_pipeline_that_writes_is_a_command_showing_what_it_asked_for() {
        var row = Example("A remote decision precedes a delayed pipeline").Single();

        await Assert.That(row.Title).IsEqualTo("Command failed · shell");
        await Assert.That(Texts(row, ToolSectionKind.Request).Single()).IsEqualTo("cat a.cs | tee copy");
        await Assert.That(Texts(row, ToolSectionKind.Operations)).IsEquivalentTo(["a.cs", "write copy"], CollectionOrdering.Matching);
        await Assert.That(Texts(row, ToolSectionKind.Decisions)).Contains("allow_once");
        await Assert.That(Section(row, ToolSectionKind.Changes)).IsNull();
    }

    [Test]
    public async Task What_changed_is_only_what_was_confirmed() {
        var failed = Example("A failed patch changed one file").Single();
        await Assert.That(failed.Title).IsEqualTo("Edit failed · 2 files requested");
        await Assert.That(Texts(failed, ToolSectionKind.Changes)).IsEquivalentTo(["edit a.cs"]);

        var denied = Row(Patch, Event("result", CanonicalEventTypes.ToolResultReceived, """{"call_id":"c1","outcome":"denied","details":{"applied_changes":{}}}"""));
        await Assert.That(denied.Title).IsEqualTo("Edit denied · 2 files requested");
        await Assert.That(Texts(denied, ToolSectionKind.Changes)).IsEquivalentTo(["No files changed"]);

        await Assert.That(Section(Row(Patch, Result("result", "c1")), ToolSectionKind.Changes)).IsNull();
    }

    /// A row says the same of an edit as a group of it does.
    [Test]
    [Arguments("succeeded", One, "Edited a.cs")]
    [Arguments("succeeded", "", "Tried to edit 2 files")]
    [Arguments("succeeded", null, "Edited 2 files")]
    [Arguments("unknown", One, "Edited a.cs · outcome unknown")]
    [Arguments("unknown", null, "Tried to edit 2 files · outcome unknown")]
    [Arguments("failed", One, "Edit failed · 2 files requested")]
    public async Task An_edit_row_claims_only_the_changes_its_result_confirms(string outcome, string? changes, string title) =>
        await Assert.That(Patched(outcome, changes).Title).IsEqualTo(title);

    const string Creates = """{"call_id":"c1","tool_name":"apply_patch","arguments":{"input":"patch"},"tool_kind":"edit","invocation":{"via":"native"},"operations":[{"tool_kind":"edit","file_change":{"op":"create","path":"a.cs"}},{"tool_kind":"edit","file_change":{"op":"create","path":"b.cs"}}]}""";

    /// The request can be cut short and a correction can change the result, so a finished edit says what its result did.
    [Test]
    [Arguments("""{"op":"create","path":"a.cs"},{"op":"create","path":"b.cs"}""", "Created 2 files")]
    [Arguments("""{"op":"create","path":"a.cs"},{"op":"delete","path":"b.cs"}""", "Edited 2 files")]
    [Arguments("""{"op":"delete","path":"b.cs"}""", "Deleted b.cs")]
    public async Task An_edit_row_says_what_its_result_did(string changes, string title) =>
        await Assert.That(Row(Creates, Event("result", CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"c1","outcome":"succeeded","details":{"applied_changes":{"items":[{{changes}}]""" + "}}}")).Title).IsEqualTo(title);

    [Test]
    public async Task An_edit_with_no_result_claims_only_the_request() =>
        await Assert.That(Row(SourceEnd.Ended, Patch).Title).IsEqualTo("Tried to edit 2 files · No final result recorded");

    [Test]
    public async Task Skill_search_and_fetch_rows_name_what_was_asked_for() =>
        await Assert.That(Example("Skill and web search are independent of retrieval").Select(r => r.Title)).IsEquivalentTo(
            ["Requested skill review", "Searched the web for tool kinds", "Fetched example.org/docs"], CollectionOrdering.Matching);

    [Test]
    public async Task A_script_and_the_calls_inside_it_are_rows_of_their_own() {
        var rows = Example("An explicit parent and three different MCP failures");

        await Assert.That(rows.Select(r => r.Title)).IsEquivalentTo(
            ["Running JavaScript", "Call failed · plugin_kcap_kcap-plans.get_plan", "Call failed · local.test", "Call failed · docs.read_resource"], CollectionOrdering.Matching);
        await Assert.That(rows[1].Parent).IsEqualTo(rows[0].Key);
        await Assert.That(rows.Select(r => r.McpGroup ?? "")).IsEquivalentTo(["", "kcap-plans", "", ""], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Agent_plan_and_question_rows_claim_only_the_request() {
        var rows = Example("A watched question accompanies plan and agent requests");

        await Assert.That(rows.Select(r => r.Title)).IsEquivalentTo(["Starting an agent", "Updating the plan", "Asked a question"], CollectionOrdering.Matching);
        await Assert.That(Texts(rows[2], ToolSectionKind.Decisions)).IsEquivalentTo(["Continue?", "answered", "Yes"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_endpoint_under_two_names_shows_both() {
        var row = Row(
            """{"call_id":"c1","tool_name":"mcp__a__get","tool_kind":"other","invocation":{"via":"mcp","mcp":{"server":"a","tool":"get","provenance":"name_parsed"}}}""",
            Event("result", CanonicalEventTypes.ToolResultReceived, """{"call_id":"c1","outcome":"succeeded","details":{"mcp":{"server":"b","tool":"get"}}}"""));

        await Assert.That(row.Title).IsEqualTo("Called a.get");
        await Assert.That(Texts(row, ToolSectionKind.Facts)).IsEquivalentTo(["a.get", "b.get"], CollectionOrdering.Matching);
    }

    /// A client may be older than the recording, and the recording older than the typed facts.
    [Test]
    [Arguments("""{"call_id":"c1","tool_name":"Read","tool_kind":"read","arguments":{"file_path":"a.cs"}}""", "Read a file · outcome unknown")]
    [Arguments("""{"call_id":"c1","tool_name":"frobnicate","arguments":{"x":1}}""", "Called frobnicate · outcome unknown")]
    [Arguments("""{"call_id":"c1","tool_name":"Read","tool_kind":"read","invocation":{"inputs":[{"role":"content","argument_pointer":"/none"}]},"arguments":{"file_path":"a.cs"}}""", "Read a file · outcome unknown")]
    public async Task A_call_without_usable_facts_shows_its_arguments(string call, string title) {
        var row = Row(call, Event("result", CanonicalEventTypes.ToolResultReceived, """{"call_id":"c1","result":"body"}"""));

        await Assert.That(row.Title).IsEqualTo(title);
        await Assert.That(Section(row, ToolSectionKind.Request)!.Previews.Single().Text).StartsWith("{");
    }

    [Test]
    public async Task An_unpaired_failure_is_a_row_that_says_so() {
        var row = ToolUsePresenter.Present(Read(Result("result", "c9", "failed")).Uses.Single());

        await Assert.That(row.IsUnmatched).IsTrue();
        await Assert.That(row.Title).IsEqualTo("Unmatched call failed");
    }

    [Test]
    public async Task Each_cut_is_flagged_and_a_replacement_keeps_both_its_halves() {
        var edits  = string.Join(",", Enumerable.Range(0, 20).Select(i => $$"""{"oldText":"old {{i}}","newText":"new {{i}}"}"""));
        var inputs = string.Join(",", Enumerable.Range(0, 20).SelectMany(i => (string[])[
            $$"""{"role":"before","argument_pointer":"/edits/{{i}}/oldText","operation_index":0}""", $$"""{"role":"after","argument_pointer":"/edits/{{i}}/newText","operation_index":0}"""]));
        var call = $$$"""{"call_id":"c1","tool_name":"edit","arguments":{"edits":[{{{edits}}}]},"tool_kind":"edit","invocation":{"inputs":[{{{inputs}}}]},"operations":[{"tool_kind":"edit","file_change":{"op":"edit","path":"a.cs"}}]}""";
        var use  = Read(Call("call", [call]), Event("result", CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"c1","outcome":"succeeded","result":"{{new string('x', 5000)}}"}""")).Uses.Single();

        var row     = ToolUsePresenter.Present(use, new(Previews: 7, PreviewLength: 100));
        var request = Section(row, ToolSectionKind.Request)!;
        await Assert.That(request.Previews.Count).IsEqualTo(6);
        await Assert.That(request.Left).IsEqualTo(34);
        await Assert.That(request.Previews[^1].Label).IsEqualTo("after");

        var output = Section(row, ToolSectionKind.Output)!.Previews.Single();
        await Assert.That((output.Text.Length, output.IsCut)).IsEqualTo((100, true));
        await Assert.That(row.Title).IsEqualTo("Edited a.cs");
    }

    [Test]
    public async Task A_group_counts_files_once_and_names_failures() {
        var rows = new List<ToolView> {
            Row(ReadFile, Result("one", "c1")), Row(Cat, Result("two", "c1")), Row(Patch, Result("three", "c1", "failed")),
            Example("A remote decision precedes a delayed pipeline").Single(),
        };

        await Assert.That(ToolUsePresenter.Summarize(rows)).IsEqualTo("Read a file, tried to edit 2 files, ran a command · 2 failed");
    }

    /// A count of files edited is of the files that were.
    [Test]
    public async Task A_group_says_what_was_done_apart_from_what_was_tried() {
        var denied = Patched("denied", "");
        var part   = Patched("failed", One);

        await Assert.That(ToolUsePresenter.Summarize([denied])).IsEqualTo("Tried to edit 2 files · 1 denied");
        await Assert.That(ToolUsePresenter.Summarize([part])).IsEqualTo("Edited a file · 1 failed");
        await Assert.That(ToolUsePresenter.Summarize([part, denied])).IsEqualTo("Edited a file · 1 failed · 1 denied");
        await Assert.That(ToolUsePresenter.Summarize([Patched("succeeded", null)])).IsEqualTo("Edited 2 files");
        await Assert.That(ToolUsePresenter.Summarize([Patched("succeeded", One)])).IsEqualTo("Edited a file");
        await Assert.That(ToolUsePresenter.Summarize([Patched("unknown", null)])).IsEqualTo("Tried to edit 2 files");
        await Assert.That(ToolUsePresenter.Summarize([Patched("unknown", One)])).IsEqualTo("Edited a file");
        await Assert.That(ToolUsePresenter.Summarize([Row(SourceEnd.Ended, Patch)])).IsEqualTo("Tried to edit 2 files · 1 without a result").Because("nothing says that it finished");

        var command = Example("A remote decision precedes a delayed pipeline").Single();
        await Assert.That(ToolUsePresenter.Summarize([command])).IsEqualTo("Ran a command · 1 failed");
        await Assert.That(ToolUsePresenter.Summarize([command with { State = ToolRowState.Denied }])).IsEqualTo("Tried to run a command · 1 denied");
    }

    [Test]
    public async Task A_group_never_reports_a_call_still_running_as_done() {
        const string plan = """{"call_id":"c1","tool_name":"TodoWrite","tool_kind":"other","invocation":{"via":"native"},"operations":[{"tool_kind":"other","plan_update":{"action":"replace"}}]}""";
        var read   = Row(ReadFile, Result("one", "c1"));
        var failed = Row(ReadFile.Replace("a.cs", "b.cs", StringComparison.Ordinal), Result("two", "c1", "failed"));

        await Assert.That(ToolUsePresenter.Summarize([Row(ReadFile)])).IsEqualTo("Reading a file");
        await Assert.That(ToolUsePresenter.Summarize([Row(Patch), Row(plan)])).IsEqualTo("Editing 2 files, updating the plan");
        await Assert.That(ToolUsePresenter.Summarize([read, Row(ReadFile)])).IsEqualTo("Read a file · 1 running");
        await Assert.That(ToolUsePresenter.Summarize([failed, Row(ReadFile)])).IsEqualTo("Reading a file · 1 failed");
        await Assert.That(ToolUsePresenter.Summarize([read, Row(plan)])).IsEqualTo("Read a file, updating the plan");
    }

    [Test]
    [Arguments(SourceEnd.Ended)]
    [Arguments(SourceEnd.Cut)]
    public async Task A_group_says_how_many_calls_have_no_result(SourceEnd end) {
        var read = Row(ReadFile, Result("one", "c1"));

        await Assert.That(ToolUsePresenter.Summarize([Row(end, ReadFile)])).IsEqualTo("Read a file · 1 without a result");
        await Assert.That(ToolUsePresenter.Summarize([read, Row(end, ReadFile), Row(end, Patch), Row(ReadFile, Result("two", "c1", "failed"))])).IsEqualTo("Read a file, tried to edit 2 files · 1 failed · 2 without a result");
    }

    [Test]
    public async Task A_row_survives_the_trip_to_a_client() {
        var row  = Example("A remote decision precedes a delayed pipeline").Single();
        var json = JsonSerializer.Serialize(row, ToolViewJsonContext.Default.ToolView);
        var back = JsonSerializer.Deserialize(json, ToolViewJsonContext.Default.ToolView)!;

        await Assert.That(back.Key).IsEqualTo(row.Key);
        await Assert.That(back.Title).IsEqualTo(row.Title);
        await Assert.That(JsonSerializer.Serialize(back, ToolViewJsonContext.Default.ToolView)).IsEqualTo(json);
    }

    /// The same read, recorded by three clients in their own words.
    [Test]
    public async Task Clients_that_read_a_file_in_different_ways_give_the_same_row() {
        ToolView[] rows = [
            Recorded("claude", """{"type":"assistant","uuid":"8d6b1c8e-2f0a-4b1c-9a57-0d8f5b1f2a01","sessionId":"s","timestamp":"2026-12-15T12:00:00Z","message":{"id":"m1","role":"assistant","model":"claude","content":[{"type":"tool_use","id":"t1","name":"Read","input":{"file_path":"a.cs"}}]}}"""),
            Recorded("claude", """{"type":"assistant","uuid":"8d6b1c8e-2f0a-4b1c-9a57-0d8f5b1f2a02","sessionId":"s","timestamp":"2026-12-15T12:00:00Z","message":{"id":"m1","role":"assistant","model":"claude","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"cat a.cs"}}]}}"""),
            Recorded("codex", """{"timestamp":"2026-12-15T12:00:00Z","type":"response_item","payload":{"type":"function_call","name":"exec_command","arguments":"{\"cmd\":\"cat a.cs\"}","call_id":"c1"}}"""),
        ];

        await Assert.That(rows.Select(r => (r.Category, r.Verb, r.Target)).Distinct().Single()).IsEqualTo((ToolRowCategory.Read, "Reading", "a.cs"));
        await Assert.That(rows.Select(r => r.Mechanism ?? "")).IsEquivalentTo(["", "shell", "shell"], CollectionOrdering.Matching);
    }

    static ToolView Recorded(string vendor, string line) {
        var facts  = FactProjection.For(vendor)!;
        var events = facts.Project(line, 1, DateTimeOffset.UnixEpoch, facts.CreateContext("s", null)).Events;
        return ToolUsePresenter.Present(Read([.. events]).Uses.Single());
    }
}
