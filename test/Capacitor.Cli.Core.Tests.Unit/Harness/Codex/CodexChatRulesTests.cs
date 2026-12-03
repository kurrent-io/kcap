namespace Capacitor.Cli.Core.Tests.Unit.Harness.Codex;

public class CodexChatRulesTests {
    static readonly DateTimeOffset Received = new(2026, 9, 4, 10, 0, 0, TimeSpan.Zero);

    static IReadOnlyList<AcpEventEnvelope> P(string line) {
        var chat = TranscriptChat.For("codex")!;
        return chat.Project(line, 1, Received, chat.CreateContext("a1", null));
    }

    [Test]
    [Arguments("hello", true)]
    [Arguments("<environment_context>", false)]
    [Arguments("# AGENTS.md instructions", false)]
    public async Task Only_visible_human_prompts_acknowledge_submitted_input(string text, bool human) {
        var chat = TranscriptChat.For("codex")!;
        var result = chat.ProjectWithInputs(Item($$"""{"type":"message","role":"user","content":[{"type":"input_text","text":"{{text}}"}]}"""), 1, Received, chat.CreateContext("a1", null));
        await Assert.That(result.SubmittedInputs).IsEquivalentTo(human ? new[] { text } : Array.Empty<string>());
        await Assert.That(result.Envelopes.Count).IsEqualTo(human ? 1 : 0);
    }

    static string Item(string payload, string ts = "2026-08-25T00:00:00Z") =>
        $$"""{"timestamp":"{{ts}}","ordinal":1,"type":"response_item","payload":{{payload}}}""";

    /// A guest's ask shows only the question, not the group's envelope around it.
    [Test]
    public async Task A_group_chat_envelope_shows_only_the_persons_message() {
        var text = "[kcap: context from the shared conversation follows]\\nYou are Codex 2, a guest.\\n\\n<shared-context>\\nroman:\\nhi\\n</shared-context>\\n\\nis it right?";
        var row = P(Item($$"""{"type":"message","role":"user","content":[{"type":"input_text","text":"{{text}}"}]}""")).Single();

        await Assert.That((row.Kind, row.Text)).IsEqualTo((AcpEventKind.UserMessage, "is it right?"));
    }

    [Test]
    public async Task User_and_assistant_messages_join_their_text_blocks() {
        var user = P(Item("""{"type":"message","role":"user","content":[{"type":"input_text","text":"a"},{"type":"input_text","text":"b"}]}"""));
        await Assert.That(user[0].Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(user[0].Text).IsEqualTo("a\nb");
        await Assert.That(user[0].TimestampIso).IsEqualTo("2026-08-25T00:00:00Z");

        var assistant = P(Item("""{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Hi"}]}"""));
        await Assert.That(assistant[0].Kind).IsEqualTo(AcpEventKind.AssistantText);
        await Assert.That(assistant[0].Text).IsEqualTo("Hi");
    }

    [Test]
    public async Task A_user_message_carries_the_records_id_as_its_source_event() {
        var line = Item("""{"type":"message","role":"user","content":[{"type":"input_text","text":"hello"}]}""");
        await Assert.That(P(line).Single().SourceEventId).IsEqualTo(TranscriptIds.CodexRecord(line));
    }

    [Test]
    public async Task Injected_preludes_developer_and_system_roles_are_skipped() {
        foreach (var prelude in new[] { "<environment_context>", "# AGENTS.md instructions", "<user_instructions>", "<permissions instructions>", "<recommended_plugins>" })
            await Assert.That(P(Item($$"""{"type":"message","role":"user","content":[{"type":"input_text","text":"{{prelude}}\nstuff"}]}"""))).IsEmpty().Because(prelude);

        await Assert.That(P(Item("""{"type":"message","role":"developer","content":[{"type":"input_text","text":"x"}]}"""))).IsEmpty();
        await Assert.That(P(Item("""{"type":"message","role":"system","content":[{"type":"input_text","text":"x"}]}"""))).IsEmpty();
    }

    [Test]
    public async Task Tool_calls_always_carry_a_json_object_input() {
        var fn = P(Item("""{"type":"function_call","name":"spawn_agent","call_id":"c1","arguments":"{\"task\":\"t\"}"}"""));
        await Assert.That(fn[0].Kind).IsEqualTo(AcpEventKind.ToolCall);
        await Assert.That(fn[0].ToolCallId).IsEqualTo("c1");
        await Assert.That(fn[0].ToolName).IsEqualTo("spawn_agent");
        await Assert.That(fn[0].ToolInputJson).IsEqualTo("""{"task":"t"}""");

        var nonObject = P(Item("""{"type":"function_call","name":"f","call_id":"c2","arguments":"not json"}"""));
        await Assert.That(nonObject[0].ToolInputJson).IsEqualTo("""{"arguments":"not json"}""");

        var custom = P(Item("""{"type":"custom_tool_call","name":"exec","call_id":"c3","input":"const r = 1;"}"""));
        await Assert.That(custom[0].ToolName).IsEqualTo("exec");
        await Assert.That(custom[0].ToolInputJson).IsEqualTo("""{"input":"const r = 1;"}""");
    }

    [Test]
    public async Task Tool_outputs_carry_string_or_block_output_capped() {
        var str = P(Item("""{"type":"function_call_output","call_id":"c1","output":"{\"ok\":true}"}"""));
        await Assert.That(str[0].Kind).IsEqualTo(AcpEventKind.ToolResult);
        await Assert.That(str[0].ToolCallId).IsEqualTo("c1");
        await Assert.That(str[0].ToolResult).IsEqualTo("""{"ok":true}""");

        var blocks = P(Item("""{"type":"custom_tool_call_output","call_id":"c3","output":[{"type":"input_text","text":"Script completed"},{"type":"input_text","text":"Output:"}]}"""));
        await Assert.That(blocks[0].ToolResult).IsEqualTo("Script completed\nOutput:");

        var big = new string('x', 5000);
        var capped = P(Item($$"""{"type":"function_call_output","call_id":"c4","output":"{{big}}"}"""));
        await Assert.That(capped[0].ToolResult!.Length).IsEqualTo(4096);
    }

    [Test]
    public async Task Reasoning_joins_summaries_and_flags_encrypted_only_content() {
        var summarized = P(Item("""{"type":"reasoning","summary":[{"type":"summary_text","text":"plan"},{"type":"summary_text","text":"more"}],"encrypted_content":"zzz"}"""));
        await Assert.That(summarized[0].Kind).IsEqualTo(AcpEventKind.AssistantThinking);
        await Assert.That(summarized[0].Text).IsEqualTo("plan\nmore");
        await Assert.That(summarized[0].ThinkingEncrypted).IsFalse();

        var encrypted = P(Item("""{"type":"reasoning","summary":[],"encrypted_content":"zzz"}"""));
        await Assert.That(encrypted[0].Text).IsNull();
        await Assert.That(encrypted[0].ThinkingEncrypted).IsTrue();
    }

    [Test]
    public async Task Every_other_envelope_and_payload_type_projects_to_nothing() {
        foreach (var type in new[] { "event_msg", "turn_context", "session_meta", "world_state", "inter_agent_communication_metadata" })
            await Assert.That(P($$$"""{"type":"{{{type}}}","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"x"}]}}""")).IsEmpty().Because(type);

        await Assert.That(P(Item("""{"type":"agent_message","content":[{"type":"input_text","text":"x"}]}"""))).IsEmpty();
        await Assert.That(P("garbage")).IsEmpty();
        await Assert.That(P(Item("""{"type":"message","role":"user","content":"not-an-array"}"""))).IsEmpty();
    }

    /// A message one agent sends another is hidden in the sender's chat, but in the recipient's own view it is the
    /// task it was given, so it shows there as a note.
    [Test]
    public async Task An_agent_message_shows_only_in_a_subagents_own_view() {
        var line = Item("""{"type":"agent_message","author":"parent","recipient":"child","content":[{"type":"output_text","text":"Review the parser"}]}""");
        var own = TranscriptChat.ForSubagent("codex")!;

        await Assert.That(P(line)).IsEmpty();
        var shown = own.Project(line, 1, Received, own.CreateContext("a1", null));
        await Assert.That((shown.Single().Kind, shown.Single().Text)).IsEqualTo((AcpEventKind.SystemNote, "Review the parser"));
    }

    /// A compaction is stored as its own event and reads as a note where it happened.
    [Test]
    public async Task A_compaction_reaches_the_chat_as_a_note() {
        var e = P("""{"timestamp":"2026-08-25T00:00:00Z","type":"compacted","payload":{"replacement_history":[{"type":"compaction","encrypted_content":"x"}]}}""");

        await Assert.That(e).Count().IsEqualTo(1);
        await Assert.That(e[0].Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(e[0].Text).IsEqualTo("Context compacted");
        await Assert.That(e[0].TimestampIso).IsEqualTo("2026-08-25T00:00:00Z");
    }

    /// Pins the vendor-neutral kind beside the raw name. Codex's shell tools have no name of their
    /// own for a read or a search, so the command decides; `exec` is its JavaScript sandbox and never
    /// reaches the shell classifier; MCP tools arrive under a bare name and land on `other` with
    /// every other unrecognised tool.
    [Test]
    public async Task Tool_calls_carry_a_vendor_neutral_kind() {
        foreach (var (payload, kind) in new[] {
            ("""{"type":"custom_tool_call","name":"apply_patch","call_id":"c","input":"*** Begin Patch"}""",                     AcpToolKind.Edit),
            ("""{"type":"function_call","name":"exec_command","call_id":"c","arguments":"{\"cmd\":\"cargo build\"}"}""",          AcpToolKind.Execute),
            ("""{"type":"function_call","name":"exec_command","call_id":"c","arguments":"{\"cmd\":\"sed -n '1,40p' a.rs\"}"}""",  AcpToolKind.Read),
            ("""{"type":"function_call","name":"exec_command","call_id":"c","arguments":"{\"cmd\":\"rg needle src\"}"}""",        AcpToolKind.Search),
            ("""{"type":"function_call","name":"exec_command","call_id":"c","arguments":"{\"cmd\":\"ls src\"}"}""",               AcpToolKind.Search),
            ("""{"type":"function_call","name":"shell","call_id":"c","arguments":"{\"command\":[\"bash\",\"-lc\",\"cat a.rs\"]}"}""", AcpToolKind.Read),
            ("""{"type":"function_call","name":"write_stdin","call_id":"c","arguments":"{\"chars\":\"y\\n\"}"}""",                AcpToolKind.Execute),
            ("""{"type":"custom_tool_call","name":"exec","call_id":"c","input":"await tool.read('cat a.rs')"}""",                 AcpToolKind.Execute),
            ("""{"type":"function_call","name":"get_issue","call_id":"c","arguments":"{\"id\":\"1\"}"}""",                        AcpToolKind.Other),
            ("""{"type":"tool_search_call","call_id":"c","arguments":{"query":"x"}}""",                                           AcpToolKind.Other),
        }) {
            var e = P(Item(payload));
            await Assert.That(e[0].ToolKind).IsEqualTo(kind).Because(payload);
        }
    }

    /// A web search reaches the chat as a settled pair — an unpaired call would read as still
    /// running — and is `fetch`, the kind a web tool gets in every lane, whichever of its actions
    /// it performs.
    [Test]
    public async Task A_web_search_reaches_the_chat_as_a_settled_fetch_pair() {
        var e = P(Item("""{"type":"web_search_call","status":"completed","action":{"type":"search","query":"acp"}}"""));

        await Assert.That(e).Count().IsEqualTo(2);
        await Assert.That(e[0].Kind).IsEqualTo(AcpEventKind.ToolCall);
        await Assert.That(e[0].ToolName).IsEqualTo("web_search");
        await Assert.That(e[0].ToolKind).IsEqualTo(AcpToolKind.Fetch);
        await Assert.That(e[1].Kind).IsEqualTo(AcpEventKind.ToolResult);
        await Assert.That(e[1].ToolCallId).IsEqualTo(e[0].ToolCallId);
        await Assert.That(e[0].ToolCallId).IsNotNull();

        foreach (var action in new[] { """{"type":"openPage","url":"https://x/y"}""", """{"type":"find_in_page","url":"https://x/y","pattern":"acp"}""" }) {
            await Assert.That(P(Item($$"""{"type":"web_search_call","status":"completed","action":{{action}}}"""))[0].ToolKind)
                .IsEqualTo(AcpToolKind.Fetch).Because(action);
        }
    }

    [Test]
    public async Task An_unknown_vendor_has_no_chat_projection() {
        await Assert.That(TranscriptChat.For("cursor")).IsNull();
        await Assert.That(TranscriptChat.For("Codex")).IsNotNull();
    }

    [Test]
    public async Task Codex_rules_yield_no_subagent_signals() {
        var chat = TranscriptChat.For("codex")!;
        var result = chat.ProjectWithInputs(Item("""{"type":"function_call","name":"spawn_agent","call_id":"c1","arguments":"{\"task\":\"t\"}"}"""), 1, Received, chat.CreateContext("a1", null));
        await Assert.That(result.Envelopes).Count().IsEqualTo(1);
        await Assert.That(result.Runs).IsEmpty();
    }

    static string UserItem(string text) =>
        Item($$"""{"type":"message","role":"user","content":[{"type":"input_text","text":{{System.Text.Json.JsonSerializer.Serialize(text)}}}]}""");

    [Test]
    [Arguments("<turn_aborted>\nThe user interrupted the previous turn.\n</turn_aborted>")]
    [Arguments("The user interrupted the previous turn on purpose. Any running unified exec processes may still be running.")]
    public async Task An_aborted_turn_is_an_interrupted_note(string text) {
        var note = P(UserItem(text)).Single();
        await Assert.That(note.Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(note.ToolKind).IsEqualTo(ChatDisplayKind.Interrupted);
    }

    /// The marker an interrupted turn records reads in a Codex chat as it does in a Claude one.
    [Test]
    public async Task The_interrupt_marker_an_aborted_turn_records_is_an_interrupted_note() {
        var note = P("""{"timestamp":"2026-08-25T00:00:00Z","type":"event_msg","payload":{"type":"turn_aborted","reason":"interrupted"}}""").Single();
        await Assert.That(note.Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(note.ToolKind).IsEqualTo(ChatDisplayKind.Interrupted);
    }

    /// Context Codex wrote ahead of the person's words in the same message is left out, the words kept.
    [Test]
    public async Task A_prelude_ahead_of_the_persons_words_shows_only_the_words() {
        var row = P(UserItem("<recommended_plugins>\n- pages\n</recommended_plugins>\n\nFix the projector rebuild")).Single();
        await Assert.That(row.Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(row.Text).IsEqualTo("Fix the projector rebuild");
    }

    [Test]
    public async Task A_shell_line_is_its_own_row_acknowledged_as_typed() {
        var chat = TranscriptChat.For("codex")!;
        var result = chat.ProjectWithInputs(UserItem("<user_shell_command>\n<command>\nkcap whoami\n</command>\n<result>\nOutput:\ndemo\n</result>\n</user_shell_command>"),
            1, Received, chat.CreateContext("a1", null));
        var row = result.Envelopes.Single();
        await Assert.That(row.ToolKind).IsEqualTo(ChatDisplayKind.Shell);
        await Assert.That(row.Text).IsEqualTo("! kcap whoami");
        await Assert.That(result.SubmittedInputs).IsEquivalentTo(new[] { "!kcap whoami" });
    }

    [Test]
    public async Task A_ci_event_is_a_trigger_note() {
        var note = P(UserItem("<ci-monitor-event>build failed</ci-monitor-event>")).Single();
        await Assert.That(note.ToolKind).IsEqualTo(ChatDisplayKind.Trigger);
        await Assert.That(note.ToolName).IsEqualTo("CI event");
        await Assert.That(note.Text).IsEqualTo("build failed");
    }

    /// Another vendor's rule leaves the same words the person's.
    [Test]
    public async Task Another_vendors_harness_text_stays_the_persons() {
        var row = P(UserItem("[System: what does this nudge mean?]")).Single();
        await Assert.That(row.Kind).IsEqualTo(AcpEventKind.UserMessage);
    }

    [Test]
    public async Task A_shell_command_a_reminder_quotes_is_not_the_one_that_ran() {
        var row = P(UserItem("<system-reminder><command>pwd</command></system-reminder>\n<user_shell_command>\n<command>\nls\n</command>\n</user_shell_command>")).Single();
        await Assert.That(row.Text).IsEqualTo("! ls");
    }

    const string TagLed = "<environment_context> is what I mean by context";

    /// A stored event as the server returns it, with what it kept beside the payload restored, then projected.
    static IReadOnlyList<AcpEventEnvelope> Stored(string payloadJson, string? vendors = null, string? metadata = null) {
        var rules   = TranscriptChat.RulesFor("codex")!;
        var payload = CanonicalEventJson.TryParse(CanonicalEventTypes.UserMessageReceived, payloadJson)!;
        rules.RestoreServerFacts(payload, vendors is null ? null : System.Text.Json.JsonElement.Parse(vendors), metadata);
        return TranscriptChat.Project(new CanonicalEvent(CanonicalEventTypes.UserMessageReceived, payload, Guid.Empty, Received), rules).Envelopes;
    }

    static string Content(string text) => $$"""{"content":{{System.Text.Json.JsonSerializer.Serialize(text)}}}""";

    /// The two places the server keeps a message's content item kinds read the same: every part the person's
    /// shows the line whole, a leading tag included.
    [Test]
    [Arguments("""{"codex":{"turn_id":"t1","content_item_kinds":["user.text"]}}""", null)]
    [Arguments(null, """{"$codexTurnId":"t1","$codexContentItemKinds":"user.text","$vendor":"codex"}""")]
    public async Task A_stored_line_whose_kinds_are_all_the_persons_shows_whole(string? vendors, string? metadata) {
        var row = Stored(Content(TagLed), vendors, metadata).Single();
        await Assert.That(row.Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(row.Text).IsEqualTo(TagLed);
    }

    /// No kinds is an older server, or an older rollout: the text alone decides, as it always did.
    [Test]
    [Arguments(null, null)]
    [Arguments("""{"pi":{"entry_id":"e"}}""", null)]
    [Arguments(null, """{"$codexTurnId":"t1"}""")]
    [Arguments(null, "{not json")]
    [Arguments("""{"codex":{"content_item_kinds":["environments.environment_context"]}}""", null)]
    [Arguments(null, """{"$codexContentItemKinds":""}""")]
    public async Task A_stored_line_without_the_persons_kinds_keeps_the_text_only_reading(string? vendors, string? metadata) =>
        await Assert.That(Stored(Content(TagLed), vendors, metadata)).IsEmpty();

    /// The message's own slug is Codex's record; what the server kept beside it only fills what the slug lacks.
    [Test]
    public async Task Kinds_the_payload_carries_win_over_the_servers() {
        const string payload = """{"content":"<environment_context> is what I mean by context","extensions":{"codex":{"content_item_kinds":["environments.environment_context"]}}}""";
        await Assert.That(Stored(payload, """{"codex":{"content_item_kinds":["user.text"]}}""")).IsEmpty();
    }

    /// The shared fixture's lines, rollout lines as Codex writes them: a line shows as the person's exactly when
    /// the fixture says it is, by its content item kinds when it has them, and then whole, a leading tag included.
    [Test]
    public async Task Codex_user_lines_show_as_the_persons_exactly_when_the_fixture_says() {
        var chat = TranscriptChat.For("codex")!;
        foreach (var line in File.ReadLines(Path.Join(AppContext.BaseDirectory, "fixtures", "codex", "codex-user-lines.jsonl"))) {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var human = doc.RootElement.GetProperty("expect_human").GetBoolean();
            var text  = doc.RootElement.GetProperty("payload").GetProperty("content")[0].GetProperty("text").GetString()!;

            var result = chat.ProjectWithInputs(line, 1, Received, chat.CreateContext("a1", null));
            var rows   = result.Envelopes.Where(e => e.Kind == AcpEventKind.UserMessage).ToList();

            await Assert.That(rows.Count).IsEqualTo(human ? 1 : 0).Because(line);
            if (human) await Assert.That(rows[0].Text).IsEqualTo(text).Because(line);
        }
    }
}
