using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using TUnit.Assertions.Enums;
using Google.Protobuf.Reflection;
using Kurrent.Agent.Schema.Events;
using static Capacitor.Tests.Helpers.RecordedEvents;

namespace Capacitor.Models.Transcripts.Tests.Unit.Replay;

public class ToolReplayTests {
    [Test]
    public async Task A_result_that_arrives_before_its_call_still_answers_it() {
        var use = Read(Result("result", "c1"), Call("call", "c1")).Uses.Single();

        await Assert.That(use.Key).IsEqualTo(new ToolUseKey(Root, Id("call"), 0));
        await Assert.That(use.State).IsEqualTo(ToolUseState.Answered);
        await Assert.That(use.Result!.Body).IsEqualTo("result");
    }

    [Test]
    public async Task A_result_in_order_wins_over_an_earlier_one_with_no_call() {
        var history = Read(Result("stray", "c1", "failed"), Call("call", "c1"), Result("own", "c1"));

        await Assert.That(history.Uses.Single(u => u.Call is not null).Result!.Body).IsEqualTo("own");
        var stray = history.Uses.Single(u => u.Call is null);
        await Assert.That(stray.Gap).IsEqualTo(ToolUseGap.NoCall);
        await Assert.That(stray.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
    }

    [Test]
    public async Task An_id_used_again_after_it_was_answered_is_another_call() {
        var history = Read(Call("first", "c1"), Result("one", "c1"), Call("second", "c1"), Result("two", "c1", "failed"));

        await Assert.That(history.Uses.Select(u => (u.Key.EventId, u.Result!.Body))).IsEquivalentTo([(Id("first"), "one"), (Id("second"), "two")]);
    }

    [Test]
    public async Task A_result_for_one_of_two_open_calls_with_the_same_id_is_given_to_neither() {
        var history = Read(Call("first", "c1"), Call("second", "c1"), Result("result", "c1"));

        await Assert.That(history.Uses.Count).IsEqualTo(3);
        await Assert.That(history.Uses.All(u => u.Gap == ToolUseGap.SharedCallId)).IsTrue();
        await Assert.That(history.Uses.Count(u => u.State == ToolUseState.Pending)).IsEqualTo(2);
    }

    [Test]
    public async Task A_failure_that_answers_nothing_stays_on_its_own() {
        var history = Read(Call("call", "c1"), Result("ok", "c1"), Result("extra", "c1", "failed"), Result("unknown", "c9", "failed"));

        await Assert.That(history.Uses.Single(u => u.Call is not null).Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Succeeded);
        await Assert.That(history.Uses.Where(u => u.Call is null).Select(u => u.Result!.Body)).IsEquivalentTo(["extra", "unknown"]);
    }

    [Test]
    public async Task Records_with_no_call_id_are_never_paired() {
        var history = Read(Call("call", ""), Result("result", ""));

        await Assert.That(history.Uses.Select(u => u.Gap)).IsEquivalentTo([ToolUseGap.NoCallId, ToolUseGap.NoCallId]);
    }

    [Test]
    public async Task Progress_never_replaces_a_final_result() {
        var use = Read(Call("call", "c1"), Progress("25%", "c1"), Progress("80%", "c1"), Result("done", "c1"), Progress("90%", "c1")).Uses.Single();

        await Assert.That(use.State).IsEqualTo(ToolUseState.Answered);
        await Assert.That(use.Progress!.Content).IsEqualTo("80%");
    }

    [Test]
    [Arguments(SourceEnd.Open, ToolUseState.Pending)]
    [Arguments(SourceEnd.Ended, ToolUseState.Missing)]
    [Arguments(SourceEnd.Cut, ToolUseState.Unavailable)]
    public async Task What_follows_the_last_event_decides_what_an_unanswered_call_is(SourceEnd end, ToolUseState expected) =>
        await Assert.That(Read(end, Call("call", "c1"), Progress("half", "c1")).Uses.Single().State).IsEqualTo(expected);

    [Test]
    public async Task Events_delivered_twice_change_nothing() {
        CanonicalEvent[] events = [
            Call("call", "c1"), Result("result", "c1"), Amend("late", "result", """ "details":{"exit_code":1} """), Usage("charge", 100, "call"),
        ];
        var history = Read([.. events, .. events]);

        await Assert.That(history.Uses.Single().Result!.Amendments.Count).IsEqualTo(1);
        await Assert.That(history.Charges.Sum(c => c.Usage.TotalTokens)).IsEqualTo(100);
    }

    [Test]
    public async Task Corrections_apply_in_order_and_keep_what_they_do_not_mention() {
        var result = Read(
            Call("call", "c1"),
            Event("result", CanonicalEventTypes.ToolResultReceived, """
                {"call_id":"c1","outcome":"unknown","origin":"reported","result":"body","extensions":{"codex":{"a":1,"b":2},"other":{"b":2}},
                 "details":{"duration_ms":0,"applied_changes":{"items":[{"op":"edit","path":"a.cs"},{"op":"edit","path":"b.cs"}]}}}
                """),
            Amend("first", "result", """ "outcome":"failed","details":{"exit_code":1} """),
            Amend("second", "result", """ "details":{"exit_code":0,"applied_changes":{"items":[{"op":"delete","path":"c.cs"}]}},"extensions":{"codex":{"b":5,"c":3}} """)
        ).Uses.Single().Result!;

        await Assert.That(result.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
        await Assert.That(result.Body).IsEqualTo("body");
        await Assert.That(result.Details!.HasDurationMs && result.Details.DurationMs == 0).IsTrue();
        await Assert.That(result.Details.ExitCode).IsEqualTo(0);
        await Assert.That(result.Details.AppliedChanges.Items.Single().Path).IsEqualTo("c.cs");
        await Assert.That(result.Extensions["codex"].Fields.Select(f => (f.Key, f.Value.NumberValue))).IsEquivalentTo([("a", 1d), ("b", 5d), ("c", 3d)]);
        await Assert.That(result.Extensions["other"].Fields.Keys).IsEquivalentTo(["b"]);
        await Assert.That(result.Amendments).IsEquivalentTo([Id("first"), Id("second")], CollectionOrdering.Matching);
    }

    /// A detail the merge does not know would be lost from every correction that carries it.
    [Test]
    public async Task A_correction_can_carry_every_detail_the_schema_has() {
        const string every = """
            {"exit_code":1,"duration_ms":2,"lines":3,"matches":4,"output_truncated":true,"applied_changes":{"items":[]},
             "mcp":{"server":"s","tool":"t"},"partial":true,"mcp_result":{"error_kind":"protocol"}}
            """;
        var details = Read(
            Call("call", "c1"),
            Event("result", CanonicalEventTypes.ToolResultReceived, """{"call_id":"c1","outcome":"failed","details":{"lines":9}}"""),
            Amend("late", "result", $""" "details":{every} """)
        ).Uses.Single().Result!.Details!;

        await Assert.That(ToolResultDetails.Descriptor.Fields.InDeclarationOrder().Where(f => !IsSet(f, details)).Select(f => f.Name)).IsEmpty();
        await Assert.That(details.Lines).IsEqualTo(3u);
    }

    /// A correction that agrees with itself can still contradict the result it corrects.
    [Test]
    [Arguments("succeeded", "plain", "{\"mcp_result\":{\"body_format\":\"call_tool_result\"}}", "body_format")]
    [Arguments("succeeded", "{}", "{\"mcp_result\":{\"body_format\":\"call_tool_result\"}}", null)]
    [Arguments("succeeded", "{}", "{\"mcp_result\":{\"is_error\":true}}", "is_error")]
    [Arguments("failed", "{}", "{\"mcp_result\":{\"is_error\":true}}", null)]
    public async Task A_correction_is_read_with_the_result_it_corrects(string outcome, string body, string details, string? fault) {
        var result = new ToolResultReceived { CallId = "c1", Outcome = outcome, Result = body };
        var late   = (ToolResultAmended)Amend("late", "result", $""" "details":{details} """).Payload;

        await Assert.That(ToolResultCorrection.Fault(result, late)).IsEqualTo(fault);
        await Assert.That(ToolResultCorrection.Apply(result, [late]).Details.McpResult is null).IsEqualTo(fault is not null);
    }

    /// Each event kept to its own size. What they come to together is nobody's to refuse.
    [Test]
    public async Task A_correction_to_a_long_list_of_changes_leaves_the_list() {
        var details = new ToolResultDetails { AppliedChanges = new() { Items = { Enumerable.Range(0, 400).Select(i => ToolOperations.FileChange(ToolTerms.Change.Edit, $"{i}.cs")) } } };
        ToolBudget.Fit(details);
        var result = new ToolResultReceived { CallId = "c1", Outcome = ToolTerms.Outcome.Failed, Details = details };
        var late   = (ToolResultAmended)Amend("late", "result", $$""" "details":{"mcp":{"server":"{{new string('s', ToolBudget.MaxAddedBytes - 200)}}","tool":"t"} } """).Payload;

        await Assert.That(ToolFactCheck.Fault(result, Id("result")) ?? ToolFactCheck.Fault(late, Id("late"))).IsNull();
        await Assert.That(ToolResultCorrection.Fault(result, late)).IsNull();
        await Assert.That(ToolResultCorrection.Apply(result, [late]).Details.AppliedChanges?.Items.Count).IsEqualTo(details.AppliedChanges.Items.Count);
    }

    [Test]
    public async Task Corrections_combined_change_a_result_as_they_do_one_by_one() {
        var result = (ToolResultReceived)Event("result", CanonicalEventTypes.ToolResultReceived,
            """{"call_id":"c1","result":"{}","outcome":"succeeded","details":{"lines":3,"exit_code":0},"extensions":{"codex":{"own":1},"claude":{"own":1}}}""").Payload;
        ToolResultAmended[] late = [.. new[] {
            """ "outcome":"denied","details":{"exit_code":1,"mcp_result":{"is_error":true,"body_format":"call_tool_result"} },"extensions":{"codex":{"a":1} } """,
            """ "details":{"duration_ms":5} """,
            """ "outcome":"failed","details":{"exit_code":2},"extensions":{"codex":{"b":1} } """,
        }.Select((said, i) => (ToolResultAmended)Amend($"late{i}", "result", said).Payload)];

        var combined = ToolResultCorrection.Combine(late);

        await Assert.That(ToolResultCorrection.Apply(result, [combined])).IsEqualTo(ToolResultCorrection.Apply(result, late));
        await Assert.That(combined.Extensions.Keys).IsEquivalentTo(["codex"]);
    }

    static string Naming(string field, string? other) => other is null ? "{}" : $$$"""{"kcap_pair":{"{{{field}}}":"{{{(other.Length > 0 ? Id(other) : "")}}}"}}""";

    static CanonicalEvent CallNaming(string name, string? result) =>
        Call(name, [$$"""{"call_id":"c1","tool_name":"Read","arguments":{},"extensions":{{Naming("result_event_id", result)}} }"""]);

    static CanonicalEvent ResultNaming(string name, string? call) =>
        Event(name, CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"c1","result":"{{name}}","extensions":{{Naming("call_event_id", call)}} }""");

    [Test]
    [Arguments(null, null, true)]
    [Arguments(null, "call", true)]
    [Arguments("result", "", true)]
    [Arguments(null, "", false)]
    [Arguments(null, "other", false)]
    [Arguments("other", null, false)]
    [Arguments("result", null, false)]
    [Arguments("result", "other", false)]
    public async Task A_result_that_came_first_answers_the_only_call_unless_either_names_another(string? result, string? call, bool isAnswer) {
        var uses = Read(ResultNaming("result", call), CallNaming("call", result)).Uses;

        await Assert.That(uses.Single(u => u.Call is not null).Result?.Body).IsEqualTo(isAnswer ? "result" : null);
        await Assert.That(uses.Select(u => u.Gap)).IsEquivalentTo(isAnswer ? (ToolUseGap[])[ToolUseGap.None] : [ToolUseGap.None, ToolUseGap.NoCall]);
    }

    [Test]
    public async Task A_result_that_came_first_is_of_neither_of_two_calls() =>
        await Assert.That(Read(Result("result", "c1"), Call("a", "c1"), Call("b", "c1")).Uses.Where(u => u.Call is not null).Select(u => u.State)).IsEquivalentTo([ToolUseState.Pending, ToolUseState.Pending]);

    /// An earlier call can have had the id, and what came first can be of that one.
    [Test]
    public async Task On_a_page_what_came_before_a_call_is_its_own_only_when_one_names_the_other() {
        var page = ReadPage(Progress("half", "c1"), Result("result", "c1"), Call("call", "c1"));

        await Assert.That(page.Uses.Select(u => (u.Call is null, u.Result?.Body, u.Progress?.Content, u.Gap))).IsEquivalentTo(
            [(true, (string?)"result", (string?)null, ToolUseGap.NoCall), (false, null, null, ToolUseGap.None)], CollectionOrdering.Matching);
        await Assert.That(page.Unresolved.Single().EventId).IsEqualTo(Id("half"));

        foreach (var events in (CanonicalEvent[][])[[ResultNaming("result", ""), CallNaming("call", "result")], [ResultNaming("result", "call"), CallNaming("call", null)], [Call("call", "c1"), Result("result", "c1")]])
            await Assert.That(ReadPage(events).Uses.Single().Result?.Body).IsEqualTo("result");
    }

    [Test]
    public async Task Each_result_answers_the_call_it_names_while_others_wait() {
        var uses = Read(CallNaming("a", null), CallNaming("b", null), CallNaming("c", null), Progress("half", "c1"), ResultNaming("of b", "b"), ResultNaming("of none", ""), ResultNaming("of a", "a"), ResultNaming("of b again", "b")).Uses;

        await Assert.That(uses.Select(u => (u.Call is null, u.Result?.Body, u.Gap))).IsEquivalentTo(
            [(false, "of a", ToolUseGap.None), (false, "of b", ToolUseGap.None), (false, null, ToolUseGap.SharedCallId), (true, "of none", ToolUseGap.NoCall), (true, (string?)"of b again", ToolUseGap.NoCall)],
            CollectionOrdering.Matching);
    }

    /// The one a call names may not be its own, which only another result of it tells.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_call_has_the_early_result_it_names_until_one_of_its_own_comes(bool hasItsOwn) {
        CanonicalEvent[] early = [ResultNaming("first", ""), ResultNaming("second", "")];
        var call = CallNaming("call", "first");

        foreach (var events in hasItsOwn ? (CanonicalEvent[][])[[.. early, call, ResultNaming("own", null)], [.. early, ResultNaming("own", "call"), call]] : [[.. early, call]]) {
            var uses = Read(events).Uses;

            await Assert.That(uses.Single(u => u.Call is not null).Result?.Body).IsEqualTo(hasItsOwn ? "own" : "first");
            await Assert.That(uses.Where(u => u.Call is null).Select(u => u.Result!.Body)).IsEquivalentTo(hasItsOwn ? (string[])["first", "second"] : ["second"]);
        }
    }

    /// One that names nothing may be another call's, so it does not take the place of one that says whose it is.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_call_keeps_the_result_that_named_it_before_it_came(bool isUsedAgain) {
        CanonicalEvent[] events = [ResultNaming("own", "a"), CallNaming("a", null), ResultNaming("other", null), .. isUsedAgain ? (CanonicalEvent[])[CallNaming("b", null)] : []];

        await Assert.That(Read(events).Uses.Select(u => (u.Call is null, u.Result?.Body, u.Gap))).IsEquivalentTo(
            [(false, (string?)"own", ToolUseGap.None), (true, "other", ToolUseGap.NoCall), .. isUsedAgain ? ((bool, string?, ToolUseGap)[])[(false, null, ToolUseGap.None)] : []],
            CollectionOrdering.Matching);
    }

    /// A name that can be no event's is neither that of the call, nor the word that there is none, nor no word at all.
    [Test]
    [Arguments("""{"call_event_id":"bad"}""")]
    [Arguments("""{"call_event_id":"00000000-0000-0000-0000-000000000000"}""")]
    [Arguments("""{"call_event_id":42}""")]
    [Arguments("{}")]
    public async Task A_result_that_names_what_can_be_no_event_answers_nothing(string pair) {
        var result = Event("result", CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"c1","result":"result","extensions":{"kcap_pair":{{pair}} } }""");

        foreach (var events in (CanonicalEvent[][])[[result, CallNaming("call", "result")], [CallNaming("call", null), result], [CallNaming("call", null) with { EventId = Guid.AllBitsSet }, result]])
            await Assert.That(Read(events).Uses.Select(u => u.Gap)).IsEquivalentTo([ToolUseGap.None, ToolUseGap.NoCall]);
    }

    [Test]
    public async Task A_result_that_names_an_event_with_its_id_in_two_slots_answers_neither() {
        const string slot = """{"call_id":"c1","tool_name":"Read","arguments":{} }""";
        var call = Call("call", slot, slot);

        foreach (var events in (CanonicalEvent[][])[[call, ResultNaming("result", "call")], [ResultNaming("result", "call"), call]])
            await Assert.That(Read(events).Uses.Where(u => u.Call is not null).Select(u => u.Result)).IsEquivalentTo([(ToolUseResult?)null, null]);
    }

    [Test]
    public async Task A_correction_does_not_say_whose_a_result_is() {
        var corrected = Amend("late", "result", $""" "outcome":"failed","extensions":{Naming("call_event_id", "other")} """);

        foreach (var events in (CanonicalEvent[][])[[Result("result", "c1"), corrected, Call("call", "c1")], [Call("call", "c1"), Result("result", "c1"), corrected]]) {
            var read = Read(events);

            await Assert.That((read.Uses.Single().Result!.Outcome, read.Rejected.Single().EventId)).IsEqualTo((ToolTerms.Outcome.Succeeded, Id("late")));
        }
    }

    static bool IsSet(FieldDescriptor field, ToolResultDetails details) => field.Accessor.HasValue(details);

    [Test]
    public async Task A_correction_waits_for_its_result_and_is_refused_by_anything_else() {
        var waiting = Read(Call("call", "c1"), Amend("late", "result", """ "outcome":"failed" """));
        await Assert.That(waiting.Uses.Single().State).IsEqualTo(ToolUseState.Pending);
        await Assert.That(waiting.Unresolved.Single().Target).IsEqualTo(Id("result"));

        var arrived = Read(Call("call", "c1"), Amend("late", "result", """ "outcome":"failed" """), Result("result", "c1"));
        await Assert.That(arrived.Uses.Single().Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
        await Assert.That(arrived.Unresolved).IsEmpty();

        var wrong = Read(Call("call", "c1"), Result("result", "c1"), Amend("late", "call", """ "outcome":"failed" """));
        await Assert.That(wrong.Uses.Single().Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Succeeded);
        await Assert.That(wrong.Rejected.Single().EventId).IsEqualTo(Id("late"));
    }

    [Test]
    public async Task A_correction_never_reaches_into_another_source() {
        var replay = new ToolReplay();
        replay.Add(Root, [Call("call", "c1"), Result("result", "c1")]);
        replay.Add(Child("child"), Amend("late", "result", """ "outcome":"failed" """));
        var history = replay.Read();

        await Assert.That(history.Uses.Single().Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Succeeded);
        await Assert.That(history.Rejected.Single().Source).IsEqualTo(Child("child"));
    }

    [Test]
    public async Task A_parent_must_be_a_call_that_is_there_and_not_inside_its_own_child() {
        static string Inside(string callId, string parent, int slot) =>
            $$"""{"call_id":"{{callId}}","tool_name":"t","invocation":{"parent_call":{"call_event_id":"{{parent}}","call_index":{{slot}} } } }""";

        var history = Read(
            Call("outer", "o"), Call("inner", [Inside("i", "outer", 0)]), Call("beyond", [Inside("b", "outer", 1)]), Call("early", [Inside("e", "nowhere", 0)]),
            Call("x", [Inside("x", "y", 0)]), Call("y", [Inside("y", "x", 0)]), Call("under", [Inside("u", "x", 0)]));
        var calls = history.Uses.ToDictionary(u => u.Call!.CallId);

        await Assert.That(calls["i"].Parent).IsEqualTo(calls["o"].Key);
        await Assert.That(calls["u"].Parent).IsEqualTo(calls["x"].Key);
        await Assert.That(((string[])["b", "e", "x", "y"]).Where(c => calls[c].Parent is not null)).IsEmpty();
        await Assert.That(history.Unresolved.Select(r => r.EventId)).IsEquivalentTo([Id("early")]);
        await Assert.That(history.Rejected.Select(r => r.EventId)).IsEquivalentTo([Id("beyond"), Id("x"), Id("y")]);
    }

    [Test]
    public async Task A_charge_counts_once_wherever_its_echoes_are() {
        var history = Read(
            Usage("charge", 1710, "text", "thinking", "calls"), Text("thinking"), Text("text"), Call("calls", "c1"),
            Usage("charge", 1710, "text", "thinking", "calls"), Text("next"), Usage("equal", 1710, "next"));

        await Assert.That(history.Charges.Select(c => (c.Charged, c.Usage.TotalTokens))).IsEquivalentTo([((Guid?)Id("text"), 1710L), (Id("next"), 1710L)]);
        await Assert.That(history.Unresolved).IsEmpty();
    }

    [Test]
    public async Task Usage_also_stored_on_an_event_of_the_response_is_not_counted_again() {
        var history = Read(
            Text("text") with { Usage = new() { TotalTokens = 10 } }, Usage("charge", 10, "text"),
            Text("older") with { Usage = new() { TotalTokens = 5 } }, Text("echo") with { Usage = new() { TotalTokens = 5 }, UsageIsEcho = true });

        await Assert.That(history.Charges.Select(c => (c.Id, c.Usage.TotalTokens))).IsEquivalentTo([(Id("charge"), 10L), (Id("older"), 5L)]);
    }

    [Test]
    public async Task A_charge_must_have_one_owner_among_assistant_events() {
        var two = Event("two", CanonicalEventTypes.UsageApplied, """
            {"anchor_event_id":"text","usage":{"total_tokens":1},"targets":[{"event_id":"text","is_echo":false},{"event_id":"call","is_echo":false}]}
            """);
        var history = Read(Text("text"), Call("call", "c1"), Result("result", "c1"), two, Usage("charge", 5, "text", "result"), Usage("early", 7, "nowhere"));

        await Assert.That(history.Charges.Select(c => c.Usage.TotalTokens)).IsEquivalentTo([5L, 7L]);
        await Assert.That(history.Rejected.Select(r => (r.EventId, r.Target))).IsEquivalentTo([(Id("two"), (Guid?)null), (Id("charge"), Id("result"))]);
        await Assert.That(history.Unresolved.Single().Target).IsEqualTo(Id("nowhere"));
    }

    [Test]
    public async Task A_child_request_recorded_in_the_root_too_is_one_interrupt_on_the_child_call() {
        const string ask    = """{"request_id":"r1","kind":"permission","call_id":"call_1","agent_id":"child"}""";
        const string answer = """{"request_id":"r1","outcome":"deny","agent_id":"child"}""";
        var replay = new ToolReplay();
        replay.Add(Root, [Call("root call", "call_1"), Event("ask copy", CanonicalEventTypes.InterruptIssued, ask), Event("answer copy", CanonicalEventTypes.InterruptResolved, answer)]);
        replay.Add(Child("child"), [Event("ask", CanonicalEventTypes.InterruptIssued, ask), Call("child call", "call_1"), Event("answer", CanonicalEventTypes.InterruptResolved, answer)]);
        var history = replay.Read();

        await Assert.That(history.Interrupts.Single().Call).IsEqualTo(new ToolUseKey(Child("child"), Id("child call"), 0));
        await Assert.That(history.Uses.Single(u => u.Key.Source == Root).Interrupts).IsEmpty();
        await Assert.That(history.Uses.Single(u => u.Key.Source == Child("child")).Interrupts.Single().Resolved!.Outcome).IsEqualTo("deny");
        await Assert.That(history.Rejected).IsEmpty();
    }

    [Test]
    [Arguments("missing", false)]
    [Arguments("root call", true)]
    public async Task A_reference_that_cannot_be_followed_is_reported_where_it_was_recorded(string target, bool isWrong) {
        var replay = new ToolReplay();
        replay.Add(Root, [
            Call("root call", "c1"),
            Event("ask", CanonicalEventTypes.InterruptIssued, $$"""{"request_id":"r1","kind":"permission","call_event_id":"{{target}}","call_index":0,"agent_id":"child"}"""),
        ]);
        replay.Add(Child("child"), Call("child call", "c2"));
        var history = replay.Read();

        await Assert.That((isWrong ? history.Rejected : history.Unresolved).Single().Source).IsEqualTo(Root);
    }

    /// With its call a result is the call's row. On its own it has only its own event to go by.
    [Test]
    public async Task A_row_keeps_its_key_once_its_call_is_known() {
        var replay = new ToolReplay();
        replay.Add(Root, Result("result", "c1"));
        await Assert.That(replay.Read().Uses.Single().Key.EventId).IsEqualTo(Id("result"));

        replay.Add(Root, Call("call", "c1"));
        await Assert.That(replay.Read().Uses.Single().Key.EventId).IsEqualTo(Id("call"));

        replay.Add(Root, Amend("late", "result", """ "outcome":"failed" """));
        await Assert.That(replay.Read().Uses.Single().Key.EventId).IsEqualTo(Id("call"));
    }

    [Test]
    public async Task An_approval_neither_answers_the_call_nor_is_guessed_for_a_reused_id() {
        var ask = Event("ask", CanonicalEventTypes.InterruptIssued, """{"request_id":"r1","kind":"permission","call_id":"c1"}""");
        var yes = Event("yes", CanonicalEventTypes.InterruptResolved, """{"request_id":"r1","outcome":"allow"}""");

        var one = Read(ask, yes, Call("call", "c1"));
        await Assert.That(one.Uses.Single().State).IsEqualTo(ToolUseState.Pending);
        await Assert.That(one.Uses.Single().Interrupts.Count).IsEqualTo(1);

        var reused = Read(ask, yes, Call("first", "c1"), Result("result", "c1"), Call("second", "c1"));
        await Assert.That(reused.Interrupts.Single().Call).IsNull();
        await Assert.That(reused.Uses.SelectMany(u => u.Interrupts)).IsEmpty();
    }

    /// An earlier call can have had the id, and a decision from before this one can be about that.
    [Test]
    public async Task On_a_page_an_approval_is_about_a_call_before_it() {
        var ask  = Event("ask", CanonicalEventTypes.InterruptIssued, """{"request_id":"r1","kind":"permission","call_id":"c1"}""");
        var copy = Event("copy", CanonicalEventTypes.InterruptIssued, """{"request_id":"r1","kind":"permission","call_id":"c1","agent_id":"a"}""");
        var call = Call("call", "c1");

        await Assert.That(ReadPage(ask, call).Interrupts.Single().Call).IsNull();
        await Assert.That(ReadPage(call, ask).Interrupts.Single().Call?.EventId).IsEqualTo(Id("call"));

        var replay = new ToolReplay();
        replay.Add(Root, copy);
        replay.Add(Child("a"), call);
        await Assert.That(replay.Read().Interrupts.Single().Call?.EventId).IsEqualTo(Id("call"));

        replay.SetStart(Child("a"), SourceStart.Cut);
        await Assert.That(replay.Read().Interrupts.Single().Call).IsNull();
    }

    /// The slot and the id name different calls, so nothing says which one was approved.
    [Test]
    [Arguments("a", 0, true)]
    [Arguments("a", 1, false)]
    public async Task An_approval_whose_references_disagree_is_about_no_call(string callId, int slot, bool agrees) {
        var ask = Event("ask", CanonicalEventTypes.InterruptIssued, $$"""{"request_id":"r1","kind":"permission","call_id":"{{callId}}","call_event_id":"calls","call_index":{{slot}}}""");
        var history = Read(Call("calls", """{"call_id":"a","tool_name":"t"}""", """{"call_id":"b","tool_name":"t"}"""), ask);

        await Assert.That(history.Interrupts.Single().Call is not null).IsEqualTo(agrees);
        await Assert.That(history.Uses.Sum(u => u.Interrupts.Count)).IsEqualTo(agrees ? 1 : 0);
        await Assert.That(history.Rejected.Count).IsEqualTo(agrees ? 0 : 1);
    }

    [Test]
    public async Task Two_names_for_an_endpoint_are_shown_and_grouped_under_neither() {
        static CanonicalEvent Mcp(string server) =>
            Call("call", [$$"""{"call_id":"c1","tool_name":"mcp__{{server}}__get","tool_kind":"other","invocation":{"via":"mcp","mcp":{"server":"{{server}}","tool":"get","server_key":"key","provenance":"name_parsed"} } }"""]);
        var reported = Event("result", CanonicalEventTypes.ToolResultReceived, """{"call_id":"c1","details":{"mcp":{"server":"my.plans","tool":"get","provenance":"harness_reported"}}}""");

        var same = Read(Mcp("my_plans"), reported).Uses.Single().Endpoint!;
        await Assert.That(same.Disputed).IsNull();
        await Assert.That(same.GroupKey).IsEqualTo("key");

        var other = Read(Mcp("issues"), reported).Uses.Single().Endpoint!;
        await Assert.That(other.Endpoint.Server).IsEqualTo("issues");
        await Assert.That(other.Disputed!.Server).IsEqualTo("my.plans");
        await Assert.That(other.GroupKey).IsNull();
    }

    [Test]
    public async Task A_call_that_contradicts_itself_keeps_its_name_and_command() {
        var call = Read(Call("call", ["""
            {"call_id":"c1","tool_name":"Bash","arguments":{"command":"rm a.cs"},"tool_kind":"read",
             "invocation":{"via":"shell","inputs":[{"role":"command","argument_pointer":"/cmd"}]},"operations":[{"tool_kind":"read","file_read":{"path":"a.cs"}}]}
            """])).Uses.Single().Call!;

        await Assert.That(call.ToolKind).IsEqualTo(AcpToolKind.Execute);
        await Assert.That(call.Operations.Count).IsEqualTo(0);
        await Assert.That(call.Arguments.Fields["command"].StringValue).IsEqualTo("rm a.cs");
        await Assert.That(call.Invocation.Partial).IsTrue();
    }
}
