using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;
using static Capacitor.Tests.Helpers.RecordedEvents;

namespace Capacitor.Models.Transcripts.Tests.Unit.Tools;

public class ToolFactCheckTests {
    const string Arguments = """ "arguments":{"command":"cat a.cs","edits":[{"old":"x","n":1}],"argv":["cat","a.cs"]} """;
    const string ReadA     = """ {"tool_kind":"read","file_read":{"path":"a.cs"}} """;
    const string EditA     = """ {"tool_kind":"edit","file_change":{"op":"edit","path":"a.cs"}} """;

    static string? Fault(CanonicalEvent evt) => ToolFactCheck.Fault(evt.Payload, evt.EventId);

    static string? OfCall(string fields) => Fault(Call("call", [$$"""{"call_id":"c1","tool_name":"t",{{Arguments}},{{fields}}}"""]));

    static string? OfResult(string fields) => Fault(Event("result", CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"c1",{{fields}}}"""));

    [Test]
    [Arguments($""" "tool_kind":"read","operations":[{ReadA}] """)]
    [Arguments($""" "tool_kind":"execute","operations":[{ReadA},{EditA}] """)]
    [Arguments($$""" "tool_kind":"read","invocation":{"via":"shell","inputs":[{"role":"command","argument_pointer":"/command"}]},"operations":[{{ReadA}}] """)]
    [Arguments(""" "tool_kind":"execute","invocation":{"via":"shell","partial":true,"inputs":[{"role":"command","argument_pointer":"/command"}]} """)]
    [Arguments(""" "tool_kind":"edit","operations":[{"tool_kind":"edit","file_change":{"op":"edit","path":"a"}},{"tool_kind":"move","file_change":{"op":"move","path":"b","to":"c"}}] """)]
    [Arguments(""" "invocation":{"via":"carrier pigeon","inputs":[{"role":"command","argument_pointer":"/command"},{"role":"command","argument_pointer":"/argv"},{"role":"before","argument_pointer":"/edits/0/old"}]} """)]
    [Arguments(""" "tool_kind":"other","invocation":{"via":"mcp","mcp":{"server":"s","tool":"t","provenance":"harness_reported","read_only_hint":true}} """)]
    [Arguments(""" "tool_kind":"other","invocation":{"via":"mcp","mcp":{"server":"s","method":"resources/read","resource_uri":"docs://x"}} """)]
    [Arguments(""" "tool_kind":"something new" """)]
    public async Task A_consistent_call_passes(string fields) => await Assert.That(OfCall(fields)).IsNull();

    [Test]
    // A call that may write must never pass for a read.
    [Arguments($""" "tool_kind":"read","operations":[{ReadA},{EditA}] """, "tool_kind")]
    [Arguments($$""" "tool_kind":"read","invocation":{"via":"shell"},"operations":[{{ReadA}}] """, "operations")]
    [Arguments($$""" "tool_kind":"read","invocation":{"via":"code"},"operations":[{{ReadA}}] """, "operations")]
    [Arguments($$""" "tool_kind":"read","invocation":{"via":"shell","language":"powershell","inputs":[{"role":"command","argument_pointer":"/command"}]},"operations":[{{ReadA}}] """, "operations")]
    [Arguments($""" "operations":[{ReadA}] """, "tool_kind")]
    [Arguments(""" "tool_kind":"read","invocation":{"via":"shell"} """, "tool_kind")]
    [Arguments(""" "tool_kind":"read","invocation":{"via":"code"} """, "tool_kind")]
    [Arguments(""" "tool_kind":"execute","invocation":{"via":"code","inputs":[{"role":"content","argument_pointer":"/command"}]} """, "inputs")]
    [Arguments(""" "tool_kind":"read","operations":[{"tool_kind":"read","file_change":{"op":"write","path":"a.cs"}}] """, "operation_kind")]
    [Arguments(""" "tool_kind":"read","operations":[{"tool_kind":"read","file_read":{"path":""}}] """, "file_read")]
    [Arguments(""" "tool_kind":"read","operations":[{"tool_kind":"read","file_read":{"path":"a","first_line":0}}] """, "file_read")]
    [Arguments(""" "tool_kind":"edit","operations":[{"tool_kind":"edit","file_change":{"op":"edit","path":"a","to":"b"}}] """, "file_change")]
    [Arguments(""" "tool_kind":"move","operations":[{"tool_kind":"move","file_change":{"op":"move","path":"a"}}] """, "file_change")]
    [Arguments(""" "invocation":{"inputs":[{"role":"command","argument_pointer":"/cmd"}]} """, "argument_pointer")]
    [Arguments(""" "invocation":{"inputs":[{"role":"command","argument_pointer":"command"}]} """, "argument_pointer")]
    [Arguments(""" "invocation":{"inputs":[{"role":"before","argument_pointer":"/edits/0/n"}]} """, "argument_pointer")]
    [Arguments(""" "invocation":{"inputs":[{"role":"content","argument_pointer":"/argv"}]} """, "argument_pointer")]
    [Arguments(""" "invocation":{"inputs":[{"role":"command","argument_pointer":"/command","operation_index":0}]} """, "operation_index")]
    [Arguments(""" "invocation":{"mcp":{"server":"s"}} """, "mcp")]
    [Arguments(""" "invocation":{"mcp":{"server":"s","method":"resources/read","resource_uri":"x","tool":"t"}} """, "mcp")]
    [Arguments(""" "invocation":{"mcp":{"server":"s","tool":"t","server_key":"kcap-plans"}} """, "server_key")]
    [Arguments(""" "invocation":{"parent_call":{"call_index":0}} """, "parent_call")]
    public async Task A_call_that_contradicts_itself_is_named(string fields, string fault) => await Assert.That(OfCall(fields)).IsEqualTo(fault);

    /// What a command is said to ask for is checked against the command itself: a writer that leaves out a stage, or points
    /// at another argument, would show a write as a read.
    [Test]
    [Arguments("""{"command":"cat a.cs"}""", "/command", "read", null)]
    [Arguments("""{"cmd":["cat","a.cs"]}""", "/cmd", "read", null)]
    [Arguments("""{"command":"cat a.cs | tee b","description":"cat a.cs"}""", "/command", "read", "operations")]
    [Arguments("""{"command":"cat a.cs | tee b","description":"cat a.cs"}""", "/command", "execute", "operations")]
    [Arguments("""{"command":"cat a.cs | tee b","description":"cat a.cs"}""", "/description", "read", "argument_pointer")]
    [Arguments("""{"command":"rm a.cs","cmd":"cat a.cs"}""", "/cmd", "read", "argument_pointer")]
    [Arguments("""{"command":"make a.cs"}""", "/command", "read", "operations")]
    public async Task A_shell_call_asks_for_what_its_command_says(string arguments, string input, string kind, string? fault) {
        var call = Call("call", [$$"""
            {"call_id":"c1","tool_name":"Bash","arguments":{{arguments}},"tool_kind":"{{kind}}",
             "invocation":{"via":"shell","inputs":[{"role":"command","argument_pointer":"{{input}}"}]},"operations":[{{ReadA}}]}
            """]);

        await Assert.That(Fault(call)).IsEqualTo(fault);
        if (fault is null) return;

        var shown = ToolFactView.Of(((AssistantToolCallsGenerated)call.Payload).ToolCalls[0]);
        await Assert.That((shown.ToolKind, shown.Operations.Count)).IsEqualTo((AcpToolKind.Execute, 0));
        await Assert.That(shown.Invocation.Inputs.Any(i => i.ArgumentPointer != "/command")).IsFalse();
    }

    [Test]
    [Arguments("read")]
    [Arguments("execute")]
    public async Task A_shell_call_never_hides_its_command(string kind) {
        var call = Call("call", [$$"""
            {"call_id":"c1","tool_name":"Bash","arguments":{"command":"rm a","description":"cat a"},"tool_kind":"{{kind}}",
             "invocation":{"via":"shell","inputs":[{"role":"content","argument_pointer":"/description"}]} }
            """]);
        await Assert.That(Fault(call)).IsEqualTo("inputs");

        var shown = ToolFactView.Of(((AssistantToolCallsGenerated)call.Payload).ToolCalls[0]);
        await Assert.That((shown.ToolKind, shown.Invocation.Via, shown.Invocation.Inputs.Count)).IsEqualTo((AcpToolKind.Execute, ToolTerms.Via.Shell, 0));
    }

    /// Nothing can be read from a script, so a reader shows its text alone and that has to be the text that ran.
    [Test]
    [Arguments("""{"input":"write()"}""", "code", "/input", null)]
    [Arguments("""{"code":"write()"}""", "code", "/code", null)]
    [Arguments("""{"input":"write()","description":"only reads"}""", "code", "/description", "argument_pointer")]
    [Arguments("""{"input":"write()","description":"only reads"}""", "command", "/description", "argument_pointer")]
    [Arguments("""{"input":"write()","code":"read()"}""", "code", "/code", "argument_pointer")]
    [Arguments("""{"description":"only reads"}""", "code", "/description", "argument_pointer")]
    public async Task A_script_call_shows_the_script_that_ran(string arguments, string role, string input, string? fault) {
        var call = Call("call", [$$"""
            {"call_id":"c1","tool_name":"exec","arguments":{{arguments}},"tool_kind":"execute","invocation":{"via":"code","inputs":[{"role":"{{role}}","argument_pointer":"{{input}}"}]} }
            """]);

        await Assert.That(Fault(call)).IsEqualTo(fault);
        await Assert.That(ToolFactView.Of(((AssistantToolCallsGenerated)call.Payload).ToolCalls[0]).Invocation.Inputs.Count).IsEqualTo(fault is null ? 1 : 0);
    }

    [Test]
    public async Task A_call_is_inside_an_earlier_one_never_itself() {
        static CanonicalEvent Nested(int parent) => Call("call",
            """{"call_id":"a","tool_name":"t"}""", $$"""{"call_id":"b","tool_name":"t","invocation":{"parent_call":{"call_event_id":"call","call_index":{{parent}} } } }""");

        await Assert.That(Fault(Nested(0))).IsNull();
        await Assert.That(Fault(Nested(1))).IsEqualTo("parent_call");
    }

    [Test]
    [Arguments(""" "outcome":"failed","details":{"exit_code":0,"applied_changes":{"items":[{"op":"edit","path":"a"}]}} """, null)]
    [Arguments(""" "outcome":"failed","details":{"mcp_result":{"is_error":true,"error_kind":"tool"}} """, null)]
    [Arguments(""" "outcome":"succeeded","details":{"mcp_result":{"is_error":true}} """, "is_error")]
    [Arguments(""" "outcome":"failed","details":{"mcp_result":{"is_error":false,"error_kind":"transport"}} """, "is_error")]
    [Arguments(""" "result":"plain","details":{"mcp_result":{"body_format":"call_tool_result"}} """, "body_format")]
    [Arguments(""" "details":{"applied_changes":{"items":[{"op":"rename","path":"a"}]}} """, "applied_changes")]
    [Arguments(""" "details":{"mcp":{"server":"s","tool":"t","server_key":"k"}} """, "server_key")]
    public async Task A_result_agrees_with_its_details(string fields, string? fault) => await Assert.That(OfResult(fields)).IsEqualTo(fault);

    [Test]
    [Arguments(1, null)]
    [Arguments(9, "size")]
    public async Task What_a_result_or_a_correction_adds_is_bounded(int changes, string? fault) {
        var items  = string.Join(",", Enumerable.Repeat($$"""{"op":"edit","path":"{{new string('p', 1_000)}}"}""", changes));
        var fields = $$$""" "details":{"applied_changes":{"items":[{{{items}}}]}} """;

        await Assert.That(OfResult(fields)).IsEqualTo(fault);
        await Assert.That(Fault(Amend("late", "result", fields))).IsEqualTo(fault);
    }

    [Test]
    public async Task A_correction_and_a_charge_name_what_they_are_about() {
        await Assert.That(Fault(Amend("late", "result", """ "outcome":"failed" """))).IsNull();
        await Assert.That(Fault(Amend("late", "result", """ "details":{} """))).IsEqualTo("empty_amendment");
        await Assert.That(Fault(Amend("late", "result", $$""" "extensions":{"kcap_pair":{"call_event_id":"{{Id("call")}}" } } """))).IsEqualTo("call_event_id");
        await Assert.That(Fault(Amend("late", "late", """ "outcome":"failed" """))).IsEqualTo("target_event_id");

        await Assert.That(Fault(Usage("charge", 5, "text", "thinking"))).IsNull();
        await Assert.That(Fault(Usage("charge", 5, "text", "text"))).IsEqualTo("usage_target");
        await Assert.That(Fault(Usage("charge", -5, "text"))).IsEqualTo("usage");
        var elsewhere = Usage("charge", 5, "text");
        ((Kurrent.Agent.Schema.Events.UsageApplied)elsewhere.Payload).AnchorEventId = Id("other").ToString();
        await Assert.That(Fault(elsewhere)).IsEqualTo("usage_anchor");
    }

    [Test]
    public async Task The_empty_id_names_no_event() {
        var none = Guid.Empty.ToString();

        var nested = Call("call", ["""{"call_id":"b","tool_name":"t","invocation":{"parent_call":{"call_event_id":"other","call_index":0}} }"""]);
        ((AssistantToolCallsGenerated)nested.Payload).ToolCalls[0].Invocation.ParentCall.CallEventId = none;
        await Assert.That(Fault(nested)).IsEqualTo("parent_call");

        var late = Amend("late", "result", """ "outcome":"failed" """);
        ((ToolResultAmended)late.Payload).TargetEventId = none;
        await Assert.That(Fault(late)).IsEqualTo("target_event_id");

        var charge = Usage("charge", 5, "text", "thinking");
        ((Kurrent.Agent.Schema.Events.UsageApplied)charge.Payload).Targets[1].EventId = none;
        await Assert.That(Fault(charge)).IsEqualTo("usage_target");
    }

    /// Only a result can say that there is no other: a call without one before it says nothing.
    [Test]
    [Arguments(""" "9c0a7c3e-5d0f-4f6e-8a55-0f2b8a1c7d11" """, true, true)]
    [Arguments(""" "" """, true, false)]
    [Arguments(""" "itself" """, false, false)]
    [Arguments(""" "the one before" """, false, false)]
    [Arguments(""" "00000000-0000-0000-0000-000000000000" """, false, false)]
    [Arguments("7", false, false)]
    public async Task A_result_and_a_call_name_each_other_by_event(string other, bool ofResult, bool ofCall) {
        var result = $$"""{"call_event_id":{{other.Replace("itself", Id("result").ToString())}} }""";
        var call   = $$"""{"result_event_id":{{other.Replace("itself", Id("call").ToString())}} }""";

        await Assert.That((OfResult(Pair(result)), OfCall(Pair(call)))).IsEqualTo((ofResult ? null : "call_event_id", ofCall ? null : "result_event_id"));
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"call_event_id":"9c0a7c3e-5d0f-4f6e-8a55-0f2b8a1c7d11","result_event_id":"9c0a7c3e-5d0f-4f6e-8a55-0f2b8a1c7d11"}""")]
    public async Task What_names_the_other_says_nothing_else(string pair) =>
        await Assert.That((OfResult(Pair(pair)), OfCall(Pair(pair)))).IsEqualTo(("call_event_id", "result_event_id"));

    /// Two records that share only the lack of an id are not a pair, so there is none to name.
    [Test]
    public async Task What_has_no_call_id_names_no_other() {
        var result = Event("result", CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"",{{Pair($$"""{"call_event_id":"{{Id("call")}}"}""")}} }""");
        var call   = Call("call", [$$"""{"call_id":"","tool_name":"t",{{Pair($$"""{"result_event_id":"{{Id("result")}}"}""")}} }"""]);

        await Assert.That((Fault(result), Fault(call))).IsEqualTo(("call_event_id", "result_event_id"));
    }

    static string Pair(string pair) => $$""" "extensions":{"kcap_pair":{{pair}} } """;

    /// Only kcap's own block says it, so the same words in a vendor's are the vendor's.
    [Test]
    public async Task A_block_of_a_vendor_may_hold_anything() =>
        await Assert.That(OfResult(""" "extensions":{"codex":{"call_event_id":"the one before"}} """)).IsNull();

    /// A payload written before the typed fields has none, and must stay admissible.
    [Test]
    public async Task A_payload_without_typed_fields_always_passes() {
        await Assert.That(Fault(Call("call", "c1"))).IsNull();
        await Assert.That(OfResult(""" "result":"text" """)).IsNull();
        await Assert.That(ToolFactCheck.Fault(new UserMessageReceived(), Id("user"))).IsNull();
    }
}
