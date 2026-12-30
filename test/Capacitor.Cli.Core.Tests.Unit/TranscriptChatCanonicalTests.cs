using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Models.Transcripts.Harness.Claude;
using Capacitor.Models.Transcripts.UserMessages;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Core.Tests.Unit;

public class TranscriptChatCanonicalTests {
    static CanonicalEvent Event(string type, object payload) => new(type, payload, Guid.NewGuid(), DateTimeOffset.UtcNow);

    static CanonicalEvent SessionStart(string? source) {
        var started = new SessionStarted();
        var slug = new Struct();
        if (source is not null) slug.Fields["source"] = Value.ForString(source);
        started.Extensions[ClaudeCodeExtension.Slug] = slug;
        return Event(CanonicalEventTypes.SessionStarted, started);
    }

    [Test]
    public async Task A_resumed_claude_session_start_is_a_restart_dated_by_the_event() {
        var evt = SessionStart("Resume");
        var result = TranscriptChat.Project(evt, ClaudeChatRules.Instance);
        await Assert.That(result.Envelopes).IsEmpty();
        await Assert.That(((RunSignal.Restarted)result.Runs.Single()).At).IsEqualTo(evt.Timestamp);
    }

    /// Compact and clear keep their process, and a first start has nothing before it to end.
    [Test]
    [Arguments("Startup")]
    [Arguments("Compact")]
    [Arguments("Clear")]
    [Arguments(null)]
    public async Task Any_other_claude_session_start_restarts_nothing(string? source) =>
        await Assert.That(TranscriptChat.Project(SessionStart(source), ClaudeChatRules.Instance).Runs).IsEmpty();

    [Test]
    public async Task A_vendor_without_the_rule_reads_a_resumed_session_start_as_nothing() =>
        await Assert.That(TranscriptChat.Project(SessionStart("Resume"), rules: null).Runs).IsEmpty();

    /// The summary record after the boundary is the compaction's row, so the stored boundary shows none
    /// for Claude; a vendor without rules still shows it.
    [Test]
    public async Task A_stored_compaction_boundary_shows_no_row_for_claude() {
        var evt = Event(CanonicalEventTypes.ContextCompacted, new ContextCompactedEvent());
        await Assert.That(TranscriptChat.Project(evt, ClaudeChatRules.Instance).Envelopes).IsEmpty();
        await Assert.That(TranscriptChat.Project(evt, rules: null).Envelopes.Single().Text).IsEqualTo(TranscriptEnvelopes.CompactedNote);
    }

    const string OrphanReport = "<task-notification>\n<task-id>b7k2</task-id>\n<task-id>__orphan_summary__:shell</task-id>\n<status>stopped</status>\n<summary>1 background shell command tasks didn't finish before the previous session ended.</summary>\n<note>No completion record was found for them in the previous session.</note>\n</task-notification>";

    static CanonicalEvent StoredReport(string? promptSource) {
        var message = new UserMessageReceived { Content = OrphanReport };
        if (promptSource is not null) {
            var slug = new Struct { Fields = { [ClaudeCodeExtension.PromptSource] = Value.ForString(promptSource) } };
            message.Extensions[ClaudeCodeExtension.Slug] = slug;
        }
        return Event(CanonicalEventTypes.UserMessageReceived, message);
    }

    /// A resume can reach the server with no session start, and the report of what the old process
    /// left running is then its only mark. A stored event may carry no origin, so the report's own
    /// shape decides.
    [Test]
    [Arguments(null)]
    [Arguments("system")]
    public async Task A_stored_report_of_work_the_previous_process_left_running_reopens_the_session(string? promptSource) {
        var evt = StoredReport(promptSource);
        var runs = TranscriptChat.Project(evt, ClaudeChatRules.Instance).Runs;
        await Assert.That(runs.OfType<RunSignal.Reopened>().Single().At).IsEqualTo(evt.Timestamp);
        await Assert.That(runs.OfType<RunSignal.Finished>().Single().AgentId).IsEqualTo("b7k2");
    }

    [Test]
    public async Task A_stored_report_the_user_typed_reopens_nothing() =>
        await Assert.That(TranscriptChat.Project(StoredReport("typed"), ClaudeChatRules.Instance).Runs.Where(r => r is RunSignal.Reopened or RunSignal.Restarted)).IsEmpty();

    [Test]
    public async Task A_user_message_is_one_row_and_one_submitted_input_without_rules() {
        var result = TranscriptChat.Project(Event(CanonicalEventTypes.UserMessageReceived, new UserMessageReceived { Content = "hello" }), rules: null);
        await Assert.That(result.Envelopes.Count).IsEqualTo(1);
        await Assert.That(result.Envelopes[0].Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(result.SubmittedInputs).IsEquivalentTo(new[] { "hello" });
    }

    [Test]
    public async Task Tool_calls_become_one_row_each_and_a_result_settles_by_call_id() {
        var calls = new AssistantToolCallsGenerated();
        calls.ToolCalls.Add(new ToolCallInfo { CallId = "t1", ToolName = "Bash", Arguments = Struct.Parser.ParseJson("""{"command":"ls"}""") });
        var rows = TranscriptChat.Project(Event(CanonicalEventTypes.AssistantToolCallsGenerated, calls), rules: null).Envelopes;
        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].ToolCallId).IsEqualTo("t1");
        await Assert.That(rows[0].ToolInputJson).IsEqualTo("""{"command":"ls"}""");

        var result = TranscriptChat.Project(Event(CanonicalEventTypes.ToolResultReceived, new ToolResultReceived { CallId = "t1", Result = "ok" }), rules: null).Envelopes;
        await Assert.That(result[0].Kind).IsEqualTo(AcpEventKind.ToolResult);
        await Assert.That(result[0].ToolCallId).IsEqualTo("t1");
    }

    [Test]
    public async Task Claude_rules_hide_a_meta_message_and_acknowledge_no_input_for_it() {
        var meta = new UserMessageReceived {
            Content = "Base directory for this skill: /s/review\n\n# Review",
            Extensions = { [ClaudeCodeExtension.Slug] = Struct.Parser.ParseJson($$"""{"{{ClaudeCodeExtension.IsMeta}}":true}""") },
        };
        var result = TranscriptChat.Project(Event(CanonicalEventTypes.UserMessageReceived, meta), ClaudeChatRules.Instance);
        await Assert.That(result.Envelopes).IsEmpty();
        await Assert.That(result.SubmittedInputs).IsEmpty();
    }

    /// The classifier gives a slash command to the person whatever the harness flagged it, so it shows
    /// and acknowledges its send like any other command.
    [Test]
    public async Task A_meta_slash_command_shows_and_acknowledges_its_send() {
        var meta = new UserMessageReceived {
            Content = "<command-name>/clear</command-name>",
            Extensions = { [ClaudeCodeExtension.Slug] = Struct.Parser.ParseJson($$"""{"{{ClaudeCodeExtension.IsMeta}}":true}""") },
        };
        var result = TranscriptChat.Project(Event(CanonicalEventTypes.UserMessageReceived, meta), ClaudeChatRules.Instance);
        await Assert.That(result.Envelopes.Single().Text).IsEqualTo("/clear");
        await Assert.That(result.SubmittedInputs).IsEquivalentTo(new[] { "/clear" });
    }

    /// The server writes it for a queued message the agent never picked up, so it is no receipt of any send.
    [Test]
    public async Task An_undelivered_user_message_is_marked_and_acknowledges_no_input() {
        var undelivered = new UserMessageReceived {
            Content = "hello",
            Extensions = { [CapacitorExtension.Slug] = Struct.Parser.ParseJson($$"""{"{{CapacitorExtension.Undelivered}}":true}""") },
        };
        foreach (var rules in new IChatDisplayRules?[] { null, ClaudeChatRules.Instance }) {
            var result = TranscriptChat.Project(Event(CanonicalEventTypes.UserMessageReceived, undelivered), rules);
            await Assert.That(result.Envelopes.Single().ToolKind).IsEqualTo(ChatDisplayKind.Undelivered);
            await Assert.That(result.Envelopes.Single().Text).IsEqualTo("hello");
            await Assert.That(result.SubmittedInputs).IsEmpty();
            await Assert.That(result.LiteralInputs).IsEmpty();
        }
    }

    /// The server writes it from the subagent-start hook, which names the agent but not its call. Claude's own records
    /// start the row, so the record only names it there and never adds a second.
    [Test]
    public async Task A_subagent_start_identifies_an_agent_with_no_call_where_the_vendor_starts_its_rows() {
        var result = TranscriptChat.Project(Event(CanonicalEventTypes.SubagentStarted, new SubagentStarted { AgentId = "a1" }), ClaudeChatRules.Instance);
        await Assert.That(result.Envelopes).IsEmpty();
        var identified = (RunSignal.Identified)result.Runs.Single();
        await Assert.That(identified.CallId).IsNull();
        await Assert.That(identified.AgentId).IsEqualTo("a1");
        await Assert.That(TranscriptChat.Project(Event(CanonicalEventTypes.SubagentStarted, new SubagentStarted()), ClaudeChatRules.Instance).Runs).IsEmpty();
    }

    [Test]
    [Arguments("codex")]
    [Arguments("gemini")]
    public async Task A_subagent_start_starts_a_named_row_where_the_vendor_starts_none(string vendor) {
        var at     = new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);
        var result = TranscriptChat.Project(
            new CanonicalEvent(CanonicalEventTypes.SubagentStarted, new SubagentStarted { AgentId = "a1", AgentType = "explorer" }, Guid.NewGuid(), at),
            TranscriptChat.RulesFor(vendor));

        var started    = (RunSignal.Started)result.Runs[0];
        var identified = (RunSignal.Identified)result.Runs[1];
        await Assert.That(started.Name).IsEqualTo("explorer");
        await Assert.That(started.At).IsEqualTo(at);
        await Assert.That(started.Kind).IsEqualTo(RunKind.Agent);
        await Assert.That(identified.CallId).IsEqualTo(started.CallId);
        await Assert.That(identified.AgentId).IsEqualTo("a1");
    }

    /// The server writes it from the subagent-stop hook, which says the subagent stopped but not how. Where
    /// start records start the rows it ends the run its start began; where the transcript starts them, as
    /// Claude's does, it names no run.
    [Test]
    public async Task A_subagent_completion_ends_a_start_record_run_and_is_a_bare_stop_under_claude() {
        var at = new DateTimeOffset(2026, 9, 17, 10, 1, 0, TimeSpan.Zero);
        CanonicalEvent Completion() => new(CanonicalEventTypes.SubagentCompleted, new SubagentCompleted { AgentId = "a1" }, Guid.NewGuid(), at);

        var plain = TranscriptChat.Project(Completion(), rules: null);
        await Assert.That(plain.Envelopes).IsEmpty();
        await Assert.That(plain.SubmittedInputs).IsEmpty();
        var finished = (RunSignal.Finished)plain.Runs.Single();
        await Assert.That(finished.CallId).IsNull();
        await Assert.That(finished.AgentId).IsEqualTo("a1");
        await Assert.That(finished.Outcome).IsNull();
        await Assert.That(finished.At).IsEqualTo(at);

        var claude = TranscriptChat.Project(Completion(), ClaudeChatRules.Instance);
        await Assert.That(claude.Envelopes).IsEmpty();
        var stopped = (RunSignal.Stopped)claude.Runs.Single();
        await Assert.That(stopped.AgentId).IsEqualTo("a1");
        await Assert.That(stopped.At).IsEqualTo(at);
        await Assert.That(TranscriptChat.Project(Event(CanonicalEventTypes.SubagentCompleted, new SubagentCompleted()), ClaudeChatRules.Instance).Runs).IsEmpty();
    }

    [Test]
    public async Task RulesFor_names_the_two_vendors_with_chat_rules() {
        await Assert.That(TranscriptChat.RulesFor("Claude")).IsSameReferenceAs(ClaudeChatRules.Instance);
        await Assert.That(TranscriptChat.RulesFor("gemini")).IsNull();
    }

    sealed class SignallingRules : IChatDisplayRules {
        public AcpEventEnvelope? Filter(CanonicalEvent evt, AcpEventEnvelope envelope, ScheduledPrompts? scheduled = null) =>
            envelope.Kind == AcpEventKind.ToolCall ? null : envelope;

        public IReadOnlyList<RunSignal> Runs(CanonicalEvent evt, AcpEventEnvelope raw) =>
            raw.Kind == AcpEventKind.ToolCall ? [new RunSignal.Started(raw.ToolCallId!, "explore", "look", evt.Timestamp)] : [];
    }

    sealed class SilentRules : IChatDisplayRules {
        public AcpEventEnvelope? Filter(CanonicalEvent evt, AcpEventEnvelope envelope, ScheduledPrompts? scheduled = null) => envelope;
    }

    static AssistantToolCallsGenerated Calls(params string[] ids) {
        var calls = new AssistantToolCallsGenerated();
        foreach (var id in ids) calls.ToolCalls.Add(new ToolCallInfo { CallId = id, ToolName = "Agent", Arguments = new Struct() });
        return calls;
    }

    [Test]
    public async Task Signals_ride_beside_the_rows_and_a_hidden_row_still_yields_its_signal() {
        var evt = Event(CanonicalEventTypes.AssistantToolCallsGenerated, Calls("t1"));
        var result = TranscriptChat.Project(evt, new SignallingRules());
        await Assert.That(result.Envelopes).IsEmpty();
        await Assert.That(result.Runs).Count().IsEqualTo(1);
        var started = (RunSignal.Started)result.Runs[0];
        await Assert.That(started.CallId).IsEqualTo("t1");
        await Assert.That(started.Name).IsEqualTo("explore");
        await Assert.That(started.At).IsEqualTo(evt.Timestamp);
    }

    [Test]
    public async Task Rules_without_an_override_and_no_rules_yield_no_signals() {
        var evt = Event(CanonicalEventTypes.AssistantToolCallsGenerated, Calls("t1"));
        await Assert.That(TranscriptChat.Project(evt, new SilentRules()).Runs).IsEmpty();
        await Assert.That(TranscriptChat.Project(evt, rules: null).Runs).IsEmpty();
        await Assert.That(TranscriptChat.Project(evt, rules: null).Envelopes).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ProjectWithInputs_collects_the_signals_of_every_event_on_a_line() {
        var chat          = new TranscriptChatProjection(ClaudeTranscriptEvents.Instance, new SignallingRules());
        const string line = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Agent","input":{}},{"type":"text","text":"hi"},{"type":"tool_use","id":"t2","name":"Agent","input":{}}]}}""";
        var result = chat.ProjectWithInputs(line, 1, DateTimeOffset.UnixEpoch, chat.CreateContext("s", null));
        await Assert.That(result.Envelopes.Select(e => e.Kind)).IsEquivalentTo(new[] { AcpEventKind.AssistantText });
        await Assert.That(result.Runs.Cast<RunSignal.Started>().Select(s => s.CallId)).IsEquivalentTo(new[] { "t1", "t2" });
    }

    /// <summary>A cancelled prompt keeps its row and acknowledges its send; the sibling that cancelled it shows a note
    /// ahead of its own row, and a compaction boundary shows no row, its summary record being the compaction's row.</summary>
    [Test]
    public async Task A_claude_cancelled_prompt_reads_as_a_note_and_a_compaction_boundary_as_nothing() {
        var chat = TranscriptChat.For("claude")!;
        var ctx  = chat.CreateContext("s", null);
        ChatProjectionResult Line(string line, int n) => chat.ProjectWithInputs(line, n, DateTimeOffset.UnixEpoch, ctx);
        const string parent = "3944ba5e-0000-0000-0000-000000000000";

        var cancelled = Line($$$"""{"type":"user","uuid":"a1b2c3d4-0000-4000-8000-0000000000c1","parentUuid":"{{{parent}}}","message":{"content":"first try"}}""", 1);
        var resubmit  = Line($$$"""{"type":"user","uuid":"a1b2c3d4-0000-4000-8000-0000000000c2","parentUuid":"{{{parent}}}","message":{"content":"second try"}}""", 2);
        var boundary  = Line("""{"type":"system","subtype":"compact_boundary","uuid":"a1b2c3d4-0000-4000-8000-0000000000c3","compactMetadata":{"trigger":"auto","preTokens":9}}""", 3);

        await Assert.That(cancelled.Envelopes.Single().Text).IsEqualTo("first try");
        await Assert.That(cancelled.SubmittedInputs).IsEquivalentTo(["first try"]);
        await Assert.That(resubmit.Envelopes.Select(e => $"{e.Kind}: {e.Text}")).IsEquivalentTo([
            $"{AcpEventKind.SystemNote}: {TranscriptEnvelopes.RetractedNote}", $"{AcpEventKind.UserMessage}: second try",
        ], CollectionOrdering.Matching);
        await Assert.That(resubmit.SubmittedInputs).IsEquivalentTo(["second try"]);
        await Assert.That(boundary.Envelopes).IsEmpty();
    }

    [Test]
    public async Task The_default_ProjectWithInputs_and_the_journal_projection_yield_no_signals() {
        var journal = TranscriptChat.Journal;
        var line = EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.ToolCall, ToolCallId: "c1", ToolName: "Agent", ToolInputJson: "{}"));
        var result = journal.ProjectWithInputs(line, 1, DateTimeOffset.UnixEpoch, journal.CreateContext("s", null));
        await Assert.That(result.Envelopes).Count().IsEqualTo(1);
        await Assert.That(result.SubmittedInputs).IsEmpty();
        await Assert.That(result.Runs).IsEmpty();
    }
}
