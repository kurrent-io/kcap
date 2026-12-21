using System.Text.Json;
using Capacitor.Models.Transcripts.Harness.Kiro;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Kiro;

/// <summary>The rules of kcap-server's Kiro normalizer, one line at a time: what each line kind emits, the ids it
/// emits them on, where a turn's time and usage land, and which lines it ignores or rejects.</summary>
public class KiroTranscriptEventsTests {
    const string Session = "5f6c2b1a9e3d4a7cbb121c2d3e4f5a6b";

    static readonly DateTimeOffset Received   = new(2026, 11, 14, 10, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset PromptTime = DateTimeOffset.FromUnixTimeSeconds(1781727363);

    static KiroContext Context(string sessionId = Session, string? agentId = null) =>
        (KiroContext)KiroTranscriptEvents.Instance.CreateContext(sessionId, agentId);

    static ProjectionResult P(string line, KiroContext? ctx = null, int lineNumber = 1) =>
        KiroTranscriptEvents.Instance.Project(line, lineNumber, Received, ctx ?? Context());

    static IReadOnlyList<CanonicalEvent> E(string line, KiroContext? ctx = null) => P(line, ctx).Events;

    const string Prompt = """{"version":"v1","kind":"Prompt","data":{"message_id":"m1","content":[{"kind":"text","data":"hello"}],"meta":{"timestamp":1781727363}}}""";

    static string PromptLine(string text) =>
        """{"version":"v1","kind":"Prompt","data":{"message_id":"m1","content":[{"kind":"text","data":"""
      + JsonSerializer.Serialize(text)
      + """}],"meta":{"timestamp":1781727363}}}""";

    static string ContentOf(string text) => ((UserMessageReceived)E(PromptLine(text))[0].Payload).Content;

    static Struct? KiroSlug(CanonicalEvent e) => SchemaExtensions.Slug(e.Payload, KiroExtension.Slug);

    // ── Prompt ─────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task A_prompt_is_a_user_message_at_its_own_time_on_its_message_id() {
        var e = E(Prompt).Single();

        await Assert.That(e.EventType).IsEqualTo(CanonicalEventTypes.UserMessageReceived);
        await Assert.That(((UserMessageReceived)e.Payload).Content).IsEqualTo("hello");
        await Assert.That(((UserMessageReceived)e.Payload).Timestamp.ToDateTimeOffset()).IsEqualTo(PromptTime);
        await Assert.That(e.Timestamp).IsEqualTo(PromptTime);
        await Assert.That(e.RecordTimestamp).IsEqualTo("2026-06-17T20:16:03.0000000+00:00");
        await Assert.That(e.EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "m1", "user"));
    }

    [Test]
    public async Task A_prompts_text_blocks_join_by_newline_and_empty_ones_drop() {
        const string line = """{"version":"v1","kind":"Prompt","data":{"message_id":"m1","content":[{"kind":"text","data":"one"},{"kind":"text","data":""},{"kind":"image","data":"x"},{"kind":"text","data":"two"}]}}""";

        await Assert.That(((UserMessageReceived)E(line)[0].Payload).Content).IsEqualTo("one\ntwo");
    }

    /// <summary>Crew's first prompt opens with the agent system prompt, and the marker runs straight on from the
    /// preceding block with no newline.</summary>
    [Test]
    public async Task A_crew_first_prompt_keeps_only_the_users_request() {
        const string text = "[AGENT SYSTEM PROMPT]\nYou are Kiro -- powered by the Kiro Crew layer.\n[END AGENT SYSTEM PROMPT]\n"
                 + "[CRITICAL RULES -- always follow these]\nShow a diff.\n[END CRITICAL RULES]\n[RUNTIME] KiroCrew dashboard\n"
                 + "[REPLY FORMAT RULES]\n(ask that inline.)[CURRENT USER REQUEST -- respond to this]\nGive me an overview of this repository";

        await Assert.That(ContentOf(text)).IsEqualTo("Give me an overview of this repository");
    }

    [Test]
    public async Task A_crew_later_prompt_keeps_only_the_users_request() {
        const string text = "[RUNTIME] KiroCrew dashboard\nThis interface is authoritative.\n\n[PROJECT] Active project directory: /work/app\n"
                 + "[RESOURCES] Host memory is tight.\n[REPLY FORMAT RULES]\n(end with options)[CURRENT USER REQUEST -- respond to this]\n"
                 + "Why are the subagents queued?\nAnd are they running now?";

        await Assert.That(ContentOf(text)).IsEqualTo("Why are the subagents queued?\nAnd are they running now?");
    }

    [Test]
    [Arguments("What does this mean?\n[CURRENT USER REQUEST -- respond to this]\nsomething")]
    [Arguments("[RUNTIME] notes for the agent\n[CURRENT USER REQUEST -- respond to this]\ndo the thing")]
    [Arguments("[AGENT SYSTEM PROMPT]\nmine\n[CURRENT USER REQUEST -- respond to this]\ndo the thing")]
    [Arguments("[RUNTIME] KiroCrew dashboard\n(rules)[CURRENT USER REQUEST -- respond to this]\n   ")]
    public async Task A_prompt_crew_did_not_wrap_or_with_an_empty_request_is_kept_whole(string text) {
        await Assert.That(ContentOf(text)).IsEqualTo(text);
    }

    /// <summary>On KAS, Crew puts what session-start hooks printed (kcap's own included) ahead of its envelope. That
    /// text is arbitrary, so a request marker quoted in it is not Crew's.</summary>
    [Test]
    [Arguments("Flows you may offer.")]
    [Arguments("A memory quoting [RUNTIME] KiroCrew x\n[CURRENT USER REQUEST -- respond to this]\nnot this")]
    public async Task A_crew_prompt_behind_hook_output_keeps_only_the_users_request(string hookOutput) {
        var text = $"[Hook context]\n{hookOutput}\n[End hook context]\n\n[AGENT SYSTEM PROMPT]\nYou are Kiro.\n[RUNTIME] KiroCrew dashboard\n"
                 + "(ask that inline.)[CURRENT USER REQUEST -- respond to this]\nReply with the single word pelican";

        await Assert.That(ContentOf(text)).IsEqualTo("Reply with the single word pelican");
    }

    [Test]
    [Arguments("[SESSION RESUMED -- the agent system prompt sits in the restored conversation.]")]
    [Arguments("[REINJECTED AFTER COMPACTION -- response preferences]")]
    [Arguments("[System: the user asked for another answer]\n")]
    public async Task A_crew_prompt_after_a_resume_compaction_or_regenerate_keeps_only_the_users_request(string opener) {
        var text = opener + "\n[RUNTIME] KiroCrew dashboard\n(inline.)[CURRENT USER REQUEST -- respond to this]\nand now?";

        await Assert.That(ContentOf(text)).IsEqualTo("and now?");
    }

    /// <summary>Crew opens a sub-agent's request with its own note about AWS.</summary>
    [Test]
    [Arguments("[SESSION CONTEXT -- background reference only]\n")]
    [Arguments("")]
    public async Task A_crew_sub_agents_request_drops_crews_aws_note(string opening) {
        var text = opening + "[RUNTIME] KiroCrew subagent\n[CURRENT USER REQUEST -- respond to this]\n"
                 + "[AWS ACCESS] Run `aws` plainly. Pass `--profile <name>` only with a name the owner gave you.\n\nCount the words in note.txt";

        await Assert.That(ContentOf(text)).IsEqualTo("Count the words in note.txt");
    }

    [Test]
    public async Task A_dashboard_request_opening_like_crews_aws_note_is_kept_whole() {
        const string request = "[AWS ACCESS] Production fails with the staging profile.\n\nExplain the failure.";

        await Assert.That(ContentOf("[RUNTIME] KiroCrew dashboard\n(inline.)[CURRENT USER REQUEST -- respond to this]\n" + request)).IsEqualTo(request);
    }

    [Test]
    public async Task Hook_output_ahead_of_a_prompt_crew_did_not_wrap_is_kept_whole() {
        const string text = "[Hook context]\nmine\n[End hook context]\n\nwhy?";

        await Assert.That(ContentOf(text)).IsEqualTo(text);
    }

    [Test]
    public async Task A_crew_request_keeps_its_leading_indentation() {
        const string text = "[RUNTIME] KiroCrew dashboard\n(rules)[CURRENT USER REQUEST -- respond to this]\n    var x = 1;\nwhy?";

        await Assert.That(ContentOf(text)).IsEqualTo("    var x = 1;\nwhy?");
    }

    [Test]
    public async Task A_prompt_with_no_text_emits_nothing_and_leaves_the_turn_time() {
        var ctx = Context();
        P(Prompt, ctx);

        const string empty = """{"version":"v1","kind":"Prompt","data":{"message_id":"m9","content":[{"kind":"text","data":""}],"meta":{"timestamp":1791384000}}}""";

        await Assert.That(E(empty, ctx)).IsEmpty();
        await Assert.That(ctx.LastPromptAt).IsEqualTo(PromptTime);
    }

    [Test]
    public async Task A_prompt_without_a_time_takes_the_earliest_instant_and_keeps_the_turn_time() {
        var ctx = Context();
        P(Prompt, ctx);

        var e = E("""{"version":"v1","kind":"Prompt","data":{"message_id":"m2","content":[{"kind":"text","data":"again"}]}}""", ctx)[0];

        await Assert.That(e.Timestamp).IsEqualTo(DateTimeOffset.MinValue);
        await Assert.That(((UserMessageReceived)e.Payload).Timestamp.ToDateTimeOffset()).IsEqualTo(DateTimeOffset.MinValue);
        await Assert.That(e.RecordTimestamp).IsNull();
        await Assert.That(ctx.LastPromptAt).IsEqualTo(PromptTime);
    }

    /// <summary>The server fails such a line when it converts the time, before it records it for the turn.</summary>
    [Test]
    public async Task A_prompt_time_outside_the_calendar_rejects_the_line_and_leaves_the_turn_time() {
        var ctx = Context();
        P(Prompt, ctx);

        var result = P(Prompt.Replace("1781727363", "999999999999", StringComparison.Ordinal), ctx);

        await Assert.That(result.Rejected).IsNotNull();
        await Assert.That(ctx.LastPromptAt).IsEqualTo(PromptTime);
    }

    // ── AssistantMessage ───────────────────────────────────────────────────────────────────────

    [Test]
    public async Task An_assistant_message_emits_its_text_then_its_tool_call_a_tick_apart() {
        var ctx = Context();
        P(Prompt, ctx);

        var events = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"On it."},{"kind":"toolUse","data":{"toolUseId":"tooluse_A","name":"execute_bash","input":{"__tool_use_purpose":"list","command":"ls"}}}]}}""", ctx);

        await Assert.That(events.Count).IsEqualTo(2);
        await Assert.That(((AssistantTextGenerated)events[0].Payload).Content).IsEqualTo("On it.");
        await Assert.That(events[0].EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "m2", "text:0"));
        await Assert.That(events[0].Timestamp).IsEqualTo(PromptTime);
        await Assert.That(events[0].RecordTimestamp).IsEqualTo("2026-06-17T20:16:03.0000000+00:00");

        var call = ((AssistantToolCallsGenerated)events[1].Payload).ToolCalls.Single();
        await Assert.That(call.CallId).IsEqualTo("tooluse_A");
        await Assert.That(call.ToolName).IsEqualTo("execute_bash");
        await Assert.That(call.ToolKind).IsEqualTo(AcpToolKind.Execute);
        await Assert.That(call.Arguments.Fields["command"].StringValue).IsEqualTo("ls");
        await Assert.That(events[1].EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "m2", "tool:tooluse_A"));
        await Assert.That(events[1].Timestamp).IsEqualTo(PromptTime.AddTicks(1));
        await Assert.That(((AssistantToolCallsGenerated)events[1].Payload).Timestamp.ToDateTimeOffset()).IsEqualTo(PromptTime.AddTicks(1));

        await Assert.That(events.All(e => e.Usage is null && KiroSlug(e) is null)).IsTrue();
    }

    /// <summary>Kiro writes an empty text block beside a tool call; it emits nothing and takes no position.</summary>
    [Test]
    public async Task An_empty_text_block_emits_nothing_and_takes_no_position() {
        var events = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":""},{"kind":"toolUse","data":{"toolUseId":"t","name":"read","input":{}}},{"kind":"text","data":"after"}]}}""");

        await Assert.That(events.Select(e => e.EventType)).IsEquivalentTo([CanonicalEventTypes.AssistantToolCallsGenerated, CanonicalEventTypes.AssistantTextGenerated]);
        await Assert.That(events[1].EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "m2", "text:1"));
    }

    [Test]
    public async Task Several_text_blocks_in_one_message_take_distinct_ids() {
        var events = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"a1","content":[{"kind":"text","data":"First."},{"kind":"text","data":"Second."}]}}""");

        await Assert.That(events.Select(e => ((AssistantTextGenerated)e.Payload).Content)).IsEquivalentTo(["First.", "Second."]);
        await Assert.That(events[0].EventId).IsNotEqualTo(events[1].EventId);
    }

    [Test]
    [Arguments("""{"kind":"toolUse","data":{"name":"fs_read"}}""")]
    [Arguments("""{"kind":"toolUse","data":{"toolUseId":"t1"}}""")]
    [Arguments("""{"kind":"toolUse","data":"t1"}""")]
    [Arguments("""{"kind":"image","data":"x"}""")]
    [Arguments("\"text\"")]
    public async Task A_block_it_cannot_name_emits_nothing(string block) {
        await Assert.That(E($$$"""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{{{block}}}]}}""")).IsEmpty();
    }

    [Test]
    public async Task A_tool_input_that_is_not_an_object_leaves_the_arguments_unset() {
        var call = ((AssistantToolCallsGenerated)E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"toolUse","data":{"toolUseId":"t1","name":"execute_bash","input":"ls"}}]}}""")[0].Payload).ToolCalls[0];

        await Assert.That(call.Arguments).IsNull();
    }

    [Test]
    public async Task A_reply_before_any_prompt_takes_the_earliest_instant_and_no_record_time() {
        var events = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"a"},{"kind":"text","data":"b"}]}}""");

        await Assert.That(events[0].Timestamp).IsEqualTo(DateTimeOffset.MinValue);
        await Assert.That(events[1].Timestamp).IsEqualTo(DateTimeOffset.MinValue.AddTicks(1));
        await Assert.That(events.All(e => e.RecordTimestamp is null)).IsTrue();
    }

    [Test]
    public async Task The_turn_time_spans_batches() {
        var ctx = Context();
        P(Prompt, ctx);
        ctx.BeginBatch();

        var e = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"yo"}]}}""", ctx)[0];

        await Assert.That(e.Timestamp).IsEqualTo(PromptTime);
    }

    /// <summary>A caller resuming a stream past its prompt seeds the turn time.</summary>
    [Test]
    public async Task A_seeded_turn_time_stamps_the_turns_replies() {
        var ctx = Context();
        ctx.LastPromptAt = PromptTime;

        var e = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"yo"}]}}""", ctx)[0];

        await Assert.That(e.Timestamp).IsEqualTo(PromptTime);
        await Assert.That(e.RecordTimestamp).IsEqualTo("2026-06-17T20:16:03.0000000+00:00");
    }

    // ── usage the recorder copied from Kiro's sidecar ──────────────────────────────────────────

    [Test]
    public async Task Credits_and_context_fill_ride_the_kiro_slug_with_no_token_usage() {
        var e = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"Done."}],"_kcap_usage":{"credits":0.7672,"context_usage_percentage":5.2612}}}""")[0];

        var slug = KiroSlug(e)!;
        await Assert.That(slug.Fields["credits"].NumberValue).IsEqualTo(0.7672);
        await Assert.That(slug.Fields["context_usage_percentage"].NumberValue).IsEqualTo(5.2612);
        await Assert.That(e.Usage).IsNull();
    }

    /// <summary>The server's record writes every field, so a fill Kiro did not report is a null, not absent.</summary>
    [Test]
    public async Task A_missing_context_fill_is_null_on_the_slug() {
        var slug = KiroSlug(E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"Done."}],"_kcap_usage":{"credits":0.1}}}""")[0])!;

        await Assert.That(slug.Fields["context_usage_percentage"].KindCase).IsEqualTo(Value.KindOneofCase.NullValue);
    }

    [Test]
    public async Task Positive_token_counts_with_a_model_are_the_turns_usage() {
        var e = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"Done."}],"_kcap_usage":{"credits":0.1,"context_usage_percentage":7.5,"input_token_count":1200,"output_token_count":340,"model":"minimax-m2.5"}}}""")[0];

        await Assert.That(e.Usage!.Model).IsEqualTo("minimax-m2.5");
        await Assert.That(e.Usage.InputTokens).IsEqualTo(1200L);
        await Assert.That(e.Usage.OutputTokens).IsEqualTo(340L);
        await Assert.That(e.Usage.TotalTokens).IsEqualTo(1540L);
        await Assert.That(e.UsageIsEcho).IsFalse();
        await Assert.That(KiroSlug(e)!.Fields["credits"].NumberValue).IsEqualTo(0.1);
    }

    /// <summary>The server drops a count that is not positive before it writes the usage, so it is neither stored nor summed.</summary>
    [Test]
    [Arguments("""{"input_token_count":5,"output_token_count":0,"model":"m"}""")]
    [Arguments("""{"input_token_count":5,"output_token_count":-3,"model":"m"}""")]
    [Arguments("""{"input_token_count":5,"model":"m"}""")]
    public async Task A_count_that_is_not_positive_is_left_out_of_the_usage(string usage) {
        var e = E($$$"""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"Done."}],"_kcap_usage":{{{usage}}}}}""")[0];

        await Assert.That(JsonFormatter.Default.Format(e.Usage!)).IsEqualTo("""{ "inputTokens": "5", "totalTokens": "5", "model": "m" }""");
    }

    [Test]
    [Arguments("""{"input_token_count":1200,"output_token_count":340}""")]
    [Arguments("""{"input_token_count":0,"output_token_count":0,"model":"auto","credits":0.1}""")]
    public async Task Tokens_without_a_model_or_a_positive_count_are_no_usage(string usage) {
        var e = E($$$"""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"Done."}],"_kcap_usage":{{{usage}}}}}""")[0];

        await Assert.That(e.Usage).IsNull();
    }

    [Test]
    public async Task Only_the_turns_first_event_carries_its_usage_whatever_its_kind() {
        var events = E("""{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":""},{"kind":"toolUse","data":{"toolUseId":"t1","name":"execute_bash","input":{"command":"ls"}}},{"kind":"text","data":"Ran it."}],"_kcap_usage":{"credits":0.33,"context_usage_percentage":6.1,"input_token_count":5,"model":"m"}}}""");

        await Assert.That(events[0].EventType).IsEqualTo(CanonicalEventTypes.AssistantToolCallsGenerated);
        await Assert.That(KiroSlug(events[0])!.Fields["credits"].NumberValue).IsEqualTo(0.33);
        await Assert.That(events[0].Usage!.InputTokens).IsEqualTo(5L);
        await Assert.That(KiroSlug(events[1])).IsNull();
        await Assert.That(events[1].Usage).IsNull();
    }

    // ── ToolResults ────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task A_tool_result_carries_its_text_and_status_on_its_call_id() {
        var ctx = Context();
        P(Prompt, ctx);

        var e = E("""{"version":"v1","kind":"ToolResults","data":{"message_id":"m3","content":[{"kind":"toolResult","data":{"toolUseId":"tooluse_A","content":[{"kind":"text","data":"12\n"}],"status":"success"}}]}}""", ctx).Single();

        var result = (ToolResultReceived)e.Payload;
        await Assert.That(result.CallId).IsEqualTo("tooluse_A");
        await Assert.That(result.Result).IsEqualTo("12\n");
        await Assert.That(e.EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "tooluse_A", "result"));
        await Assert.That(e.Timestamp).IsEqualTo(PromptTime);

        var slug = KiroSlug(e)!;
        await Assert.That(slug.Fields["success"].BoolValue).IsTrue();
        await Assert.That(slug.Fields["tool_name"].KindCase).IsEqualTo(Value.KindOneofCase.NullValue);
        await Assert.That(slug.Fields["status"].StringValue).IsEqualTo("success");
    }

    [Test]
    [Arguments("error", false)]
    [Arguments("cancelled", null)]
    public async Task A_status_other_than_success_reads_as_its_outcome(string status, bool? success) {
        var slug = KiroSlug(E($$$"""{"version":"v1","kind":"ToolResults","data":{"message_id":"m4","content":[{"kind":"toolResult","data":{"toolUseId":"tooluse_B","content":[{"kind":"text","data":"boom"}],"status":"{{{status}}}"}}]}}""")[0])!;

        await Assert.That(slug.Fields["status"].StringValue).IsEqualTo(status);
        await Assert.That(slug.Fields["success"].KindCase == Value.KindOneofCase.NullValue ? (bool?)null : slug.Fields["success"].BoolValue).IsEqualTo(success);
    }

    [Test]
    public async Task A_result_with_no_status_or_text_has_no_slug_and_no_result() {
        var e = E("""{"version":"v1","kind":"ToolResults","data":{"message_id":"m4","content":[{"kind":"toolResult","data":{"toolUseId":"t9"}}]}}""")[0];

        await Assert.That(KiroSlug(e)).IsNull();
        await Assert.That(((ToolResultReceived)e.Payload).Result).IsEmpty();
    }

    [Test]
    public async Task Each_result_block_with_a_call_id_is_its_own_event() {
        var events = E("""{"version":"v1","kind":"ToolResults","data":{"content":[{"kind":"toolResult","data":{"toolUseId":"a","status":"success"}},{"kind":"toolResult","data":{"content":[]}},{"kind":"text","data":"x"},{"kind":"toolResult","data":{"toolUseId":"b","status":"error"}}]}}""");

        await Assert.That(events.Select(e => ((ToolResultReceived)e.Payload).CallId)).IsEquivalentTo(["a", "b"]);
    }

    // ── KiroUsageBackfilled ────────────────────────────────────────────────────────────────────

    const string Backfill = """{"kind":"KiroUsageBackfilled","data":{"message_id":"msg-1","credits":2.0,"context_usage_percentage":40.0}}""";

    [Test]
    public async Task A_usage_backfill_restates_the_turns_credits_on_its_anchor() {
        var e = E(Backfill).Single();

        await Assert.That(e.EventType).IsEqualTo(CanonicalEventTypes.KiroUsageBackfilled);
        var backfill = (KiroUsageBackfill)e.Payload;
        await Assert.That(backfill.Credits).IsEqualTo(2.0);
        await Assert.That(backfill.ContextUsagePercentage).IsEqualTo(40.0);
        await Assert.That(e.EventId).IsEqualTo(TranscriptIds.KiroUsage(Session, "msg-1"));
    }

    [Test]
    public async Task A_resent_backfill_keeps_its_id_whatever_line_carries_it() {
        await Assert.That(P(Backfill, lineNumber: 2_000_000_009).Events[0].EventId).IsEqualTo(P(Backfill, lineNumber: 5).Events[0].EventId);
    }

    [Test]
    public async Task A_backfill_on_a_subagent_stream_is_scoped_by_the_agent() {
        await Assert.That(E(Backfill, Context(agentId: "agent-1"))[0].EventId).IsEqualTo(TranscriptIds.KiroUsage($"{Session}:agent-1", "msg-1"));
    }

    [Test]
    [Arguments("""{"kind":"KiroUsageBackfilled","data":{"credits":2.0,"context_usage_percentage":40.0}}""", "sess")]
    [Arguments("""{"kind":"KiroUsageBackfilled","data":{"message_id":"msg-1","credits":2.0}}""", "")]
    public async Task A_backfill_with_no_stable_id_is_dropped(string line, string sessionId) {
        await Assert.That(E(line, Context(sessionId))).IsEmpty();
    }

    [Test]
    public async Task A_backfill_without_credits_counts_zero() {
        await Assert.That(((KiroUsageBackfill)E("""{"kind":"KiroUsageBackfilled","data":{"message_id":"m"}}""")[0].Payload).Credits).IsEqualTo(0.0);
    }

    // ── ids ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The server keys a stream's messages by the session alone, a subagent's included.</summary>
    [Test]
    public async Task Message_ids_on_a_subagent_stream_are_keyed_by_the_session() {
        await Assert.That(E(Prompt, Context(agentId: "agent-1"))[0].EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "m1", "user"));
    }

    [Test]
    public async Task A_line_with_no_message_id_or_no_session_is_named_by_its_bytes() {
        const string line = """{"version":"v1","kind":"AssistantMessage","data":{"content":[{"kind":"text","data":"a"},{"kind":"toolUse","data":{"toolUseId":"t1","name":"x"}}]}}""";
        var events = E(line);

        await Assert.That(events[0].EventId).IsEqualTo(TranscriptIds.KiroFallback(line, "text:0"));
        await Assert.That(events[1].EventId).IsEqualTo(TranscriptIds.KiroFallback(line, "tool:t1"));
        await Assert.That(E(Prompt, Context(""))[0].EventId).IsEqualTo(TranscriptIds.KiroFallback(Prompt, "user"));
    }

    [Test]
    public async Task A_replayed_line_takes_the_same_ids() {
        const string line = """{"version":"v1","kind":"AssistantMessage","data":{"message_id":"m2","content":[{"kind":"text","data":"y"},{"kind":"toolUse","data":{"toolUseId":"tooluse_A","name":"bash","input":{}}}]}}""";

        await Assert.That(E(line).Select(e => e.EventId)).IsEquivalentTo(E(line).Select(e => e.EventId));
    }

    // ── framing ────────────────────────────────────────────────────────────────────────────────

    [Test]
    [Arguments("""{"version":"v1","kind":"Thinking","data":{"text":"…"}}""")]
    [Arguments("""{"foo":"bar"}""")]
    [Arguments("""{"kind":"Prompt","data":"x"}""")]
    [Arguments("""{"kind":"AssistantMessage","data":{"content":"x"}}""")]
    [Arguments("""{"kind":"ToolResults","data":{}}""")]
    public async Task A_line_of_no_kind_it_reads_is_ignored(string line) {
        var result = P(line);

        await Assert.That(result.Events).IsEmpty();
        await Assert.That(result.Rejected).IsNull();
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("not json")]
    [Arguments("[1,2,3]")]
    public async Task A_line_that_is_not_a_json_object_rejects(string line) {
        await Assert.That(P(line).Rejected).IsNotNull();
    }

    [Test]
    [Arguments("fs_read", AcpToolKind.Read)]
    [Arguments("read", AcpToolKind.Read)]
    [Arguments("read_file", AcpToolKind.Read)]
    [Arguments("shell", AcpToolKind.Execute)]
    [Arguments("fs_write", AcpToolKind.Edit)]
    [Arguments("execute_bash", AcpToolKind.Execute)]
    [Arguments("grep", AcpToolKind.Search)]
    [Arguments("web_fetch", AcpToolKind.Fetch)]
    [Arguments("thinking", AcpToolKind.Think)]
    [Arguments("use_aws", AcpToolKind.Other)]
    [Arguments("@github/search_code", AcpToolKind.Other)]
    public async Task A_tool_call_is_classified_by_its_native_name(string name, string kind) {
        await Assert.That(KiroToolKinds.Of(name)).IsEqualTo(kind);
    }

    // ── KAS ────────────────────────────────────────────────────────────────────────────────────

    static readonly DateTimeOffset KasTime = new(2026, 12, 14, 19, 51, 48, 335, TimeSpan.Zero);

    static string Kas(string id, string payload, string timestamp = "2026-12-14T19:51:48.335Z") =>
        $$"""{"id":"{{id}}","timestamp":"{{timestamp}}","payload":{{payload}}}""";

    /// <summary>KAS opens every Crew prompt with its session context block, whose marker runs straight on.</summary>
    [Test]
    public async Task A_kas_prompt_is_the_users_request_at_its_own_time_on_its_line_id() {
        const string envelope = "[SESSION CONTEXT -- background reference only, NOT a task to act on.\n[RUNTIME] KiroCrew dashboard\n[END OF SESSION CONTEXT])[CURRENT USER REQUEST -- respond to this]\nRead the README";
        var e = E(Kas("u1", $$"""{"type":"user","content":{{JsonSerializer.Serialize(envelope)}},"documents":[],"images":[]}""")).Single();

        await Assert.That(((UserMessageReceived)e.Payload).Content).IsEqualTo("Read the README");
        await Assert.That(e.Timestamp).IsEqualTo(KasTime);
        await Assert.That(e.EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "u1", "user"));
    }

    /// <summary>A Crew 0.15 headless chat on KAS, its envelope trimmed: the spawn hook's output ahead of Crew's
    /// envelope, and Crew's headless-run line ahead of the request.</summary>
    [Test]
    public async Task A_recorded_crew_headless_prompt_is_only_the_persons_request() {
        var ctx    = Context();
        var events = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "kiro", "crew-kas-headless-prompt.jsonl")).SelectMany(line => E(line, ctx)).ToList();

        await Assert.That(((UserMessageReceived)events[0].Payload).Content).IsEqualTo("Reply with the single word HERON-6896 and nothing else");
        await Assert.That(((AssistantTextGenerated)events[1].Payload).Content).IsEqualTo("HERON-6896");
    }

    [Test]
    public async Task A_kas_reply_is_assistant_text_and_its_reasoning_is_not() {
        var reply     = E(Kas("a1", """{"type":"assistant","content":"Both are # kcap","operationType":"Say"}""")).Single();
        var reasoning = E(Kas("a0", """{"type":"assistant","content":"...","operationType":"Reasoning","reasoningSignature":"x"}"""));

        await Assert.That(((AssistantTextGenerated)reply.Payload).Content).IsEqualTo("Both are # kcap");
        await Assert.That(reply.EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "a1", "text:0"));
        await Assert.That(reasoning).IsEmpty();
    }

    /// <summary>A call is keyed by its call id, so KAS logging it again as it is approved stores it once.</summary>
    [Test]
    public async Task A_kas_tool_call_and_its_result_pair_on_the_call_id() {
        var call   = E(Kas("call_1-call", """{"type":"tool_call","toolCallId":"call_1","toolName":"read_file","args":{"path":"README.md"},"status":"approved"}""")).Single();
        var again  = E(Kas("call_1-call2", """{"type":"tool_call","toolCallId":"call_1","toolName":"read_file","args":{"path":"README.md"},"status":"completed"}""")).Single();
        var result = E(Kas("call_1-result", """{"type":"tool_result","toolCallId":"call_1","content":"# kcap","success":true}""")).Single();

        var info = ((AssistantToolCallsGenerated)call.Payload).ToolCalls.Single();
        await Assert.That(info.CallId).IsEqualTo("call_1");
        await Assert.That(info.ToolName).IsEqualTo("read_file");
        await Assert.That(info.Arguments.Fields["path"].StringValue).IsEqualTo("README.md");
        await Assert.That(again.EventId).IsEqualTo(call.EventId);

        var received = (ToolResultReceived)result.Payload;
        await Assert.That(received.CallId).IsEqualTo("call_1");
        await Assert.That(received.Result).IsEqualTo("# kcap");
        await Assert.That(KiroSlug(result)!.Fields["success"].BoolValue).IsTrue();
        await Assert.That(result.EventId).IsEqualTo(TranscriptIds.KiroRecord(Session, "call_1", "result"));
    }

    [Test]
    [Arguments("""{"type":"turn_start","turnId":"t1"}""")]
    [Arguments("""{"type":"session_metadata","key":"contextUsage","value":{"usagePercentage":4.5}}""")]
    [Arguments("""{"type":"usage_summary","promptTurnSummaries":[]}""")]
    [Arguments("""{"type":"pending_interaction","toolCallId":"call_1"}""")]
    public async Task A_kas_line_that_is_not_conversation_emits_nothing(string payload) {
        await Assert.That(E(Kas("x", payload))).IsEmpty();
    }

    /// <summary>Keyed by the turn, so a summary logged again under a new line id counts its credits once.</summary>
    [Test]
    public async Task A_kas_usage_summary_is_its_turns_credits_and_context_fill() {
        const string summary = """{"type":"usage_summary","turnId":"t1","executionId":"t1","promptTurnSummaries":[{"unit":"credit","usage":3.25},{"unit":"credit","usage":0.5},{"unit":"request","usage":2}],"contextBreakdown":{"window":{"sizeTokens":986000,"usagePercentage":4.6}}}""";
        var e     = E(Kas("t1-usage", summary)).Single();
        var again = E(Kas("t1-usage2", summary)).Single();

        await Assert.That(e.EventType).IsEqualTo(CanonicalEventTypes.KiroUsageBackfilled);
        var backfill = (KiroUsageBackfill)e.Payload;
        await Assert.That(backfill.Credits).IsEqualTo(3.75);
        await Assert.That(backfill.ContextUsagePercentage).IsEqualTo(4.6);
        await Assert.That(e.EventId).IsEqualTo(TranscriptIds.KiroUsage(Session, "t1"));
        await Assert.That(again.EventId).IsEqualTo(e.EventId);
    }

    [Test]
    public async Task A_kas_line_with_an_unreadable_time_takes_its_turns_prompt_time() {
        var ctx = Context();
        E(Kas("u1", """{"type":"user","content":"hi"}"""), ctx);

        var reply = E(Kas("a1", """{"type":"assistant","content":"hello","operationType":"Say"}""", timestamp: "yesterday"), ctx).Single();

        await Assert.That(reply.Timestamp).IsEqualTo(KasTime);
    }
}
