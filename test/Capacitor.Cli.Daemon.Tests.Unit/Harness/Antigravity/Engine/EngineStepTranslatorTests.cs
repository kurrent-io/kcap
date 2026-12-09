using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class EngineStepTranslatorTests {
    static IEnumerable<JsonElement> Frames(string fixture) => EngineFixtures.Updates(fixture);

    static List<AcpEventEnvelope> Play(EngineStepTranslator translator, string fixture) =>
        Frames(fixture).SelectMany(translator.Apply).ToList();

    // Single quotes stand for JSON double quotes so a frame reads without escapes.
    static JsonElement Update(string json) => JsonElement.Parse(json.Replace('\'', '"'));

    static JsonElement StepFrame(string status, string type, string payload, int index = 7) =>
        Update("{'status':'CASCADE_RUN_STATUS_RUNNING','mainTrajectoryUpdate':{'stepsUpdate':{'indices':[" + index
             + "],'steps':[{'type':'" + type + "','status':'" + status + "'," + payload + "}]}}}");

    [Test]
    public async Task Hosted_fixture_yields_text_tool_calls_results_and_usage_in_order() {
        var envelopes = Play(new("gemini-test"), "stream-hosted.jsonl");

        await Assert.That(string.Join(",", envelopes.Select(e => e.Kind))).IsEqualTo(string.Join(",",
            AcpEventKind.ToolCall, AcpEventKind.Usage, AcpEventKind.TokenUsage, AcpEventKind.ToolResult,
            AcpEventKind.ToolCall, AcpEventKind.Usage, AcpEventKind.TokenUsage, AcpEventKind.ToolResult,
            AcpEventKind.AssistantText, AcpEventKind.Usage, AcpEventKind.TokenUsage));

        var read = envelopes[0];
        await Assert.That(read.ToolName).IsEqualTo("Read");
        await Assert.That(read.ToolCallId).IsEqualTo("call_17682041537532689440");
        await Assert.That(read.ToolInputJson).Contains("\"file_path\":\"/work/notes.txt\"");

        await Assert.That(envelopes[3].ToolCallId).IsEqualTo(read.ToolCallId);
        await Assert.That(envelopes[3].ToolResult).Contains("secret-in-workspace");
        await Assert.That(envelopes[3].ToolIsError).IsFalse();

        await Assert.That(envelopes[4].ToolName).IsEqualTo("Bash");
        await Assert.That(envelopes[7].ToolCallId).IsEqualTo(envelopes[4].ToolCallId);
        await Assert.That(envelopes[7].ToolResult).StartsWith("Command exited with code 0.");

        await Assert.That(envelopes[8].Text).Contains("Succeeded");

        await Assert.That(envelopes[1].Model).IsEqualTo("gemini-test");
        await Assert.That(envelopes[1].ContextWindowTokens).IsNull();
        await Assert.That(envelopes.Where(e => e.Kind == AcpEventKind.Usage).Select(e => e.ContextUsedTokens ?? -1))
            .IsEquivalentTo([13256L, 13819L, 14094L], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>The engine's input leaves out the cached reads, which the captured second generation shows: 2,617 fresh
    /// tokens on 11,202 cached. The input the server prices adds them back; thinking is part of output.</summary>
    [Test]
    public async Task Each_generation_reports_its_tokens_with_cached_reads_in_the_input() {
        var tokens = Play(new("gemini-test"), "stream-hosted.jsonl").Where(e => e.Kind == AcpEventKind.TokenUsage).ToList();

        await Assert.That(tokens.Select(t => (t.Model ?? "", t.UsageInputTokens ?? -1, t.UsageCachedInputTokens ?? -1, t.UsageOutputTokens ?? -1, t.UsageReasoningTokens ?? -1)))
            .IsEquivalentTo([
                ("gemini-test", 13256L, 0L, 469L, 369L),
                ("gemini-test", 13819L, 11202L, 184L, 130L),
                ("gemini-test", 14094L, 11770L, 330L, 110L)
            ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>The trajectory a resume reopened, as <c>GetCascadeTrajectory</c> returns it: two steps and one
    /// response's usage.</summary>
    static readonly JsonElement Reopened = Update(
        "{'numTotalSteps':2,'trajectory':{'trajectoryId':'t1','steps':[{},{}],"
      + "'generatorMetadata':[{'chatModel':{'usage':{'responseId':'r-old','inputTokens':'10'}}}]}}");

    static JsonElement Steps(params (int Index, string Step)[] steps) =>
        Update("{'status':'CASCADE_RUN_STATUS_RUNNING','mainTrajectoryUpdate':{'stepsUpdate':{'indices':["
             + string.Join(",", steps.Select(s => s.Index)) + "],'steps':[" + string.Join(",", steps.Select(s => s.Step)) + "]},"
             + "'generatorMetadatasUpdate':{'generatorMetadatas':[{'chatModel':{'usage':{'responseId':'r-old','inputTokens':'10'}}}]}}}");

    static string Planner(string text) =>
        "{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE','status':'CORTEX_STEP_STATUS_DONE','plannerResponse':{'response':'" + text + "'}}";

    /// <summary>The history boundary is the reopened trajectory's length, not any frame: a bare-status first frame
    /// followed by the full snapshot emits nothing, and a late frame carrying history beside the new turn's step emits
    /// only that step.</summary>
    [Test]
    public async Task Only_steps_past_the_reopened_trajectory_are_emitted_whichever_frame_carries_them() {
        var translator = new EngineStepTranslator(null);
        translator.MarkHistory(Reopened);

        await Assert.That(translator.Apply(Update("{'status':'CASCADE_RUN_STATUS_IDLE'}"))).IsEmpty();
        await Assert.That(translator.Apply(Steps((0, Planner("old one")), (1, Planner("old two"))))).IsEmpty();

        var late = translator.Apply(Steps((1, Planner("old two")), (2, Planner("nudge reply"))));
        await Assert.That(late.Select(e => (e.Kind, e.Text ?? ""))).IsEquivalentTo([(AcpEventKind.AssistantText, "nudge reply")]);
    }

    /// <summary>Captured from a live engine resumed for the second time: the trajectory as it reopened (11 steps), then
    /// the subscription's snapshot after the nudge and one more message (16 steps). Everything past the reopened
    /// length is emitted, the nudge's and the message's replies and their usage, and nothing before it.</summary>
    [Test]
    public async Task A_real_resume_snapshot_emits_exactly_the_steps_past_the_reopened_trajectory() {
        var reopened = JsonElement.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Harness", "Antigravity", "Engine", "Fixtures", "resume-trajectory.json")));
        var snapshot = Frames("resume-snapshot.jsonl").Single();
        var steps    = snapshot.GetProperty("mainTrajectoryUpdate").GetProperty("stepsUpdate").GetProperty("steps").EnumerateArray().ToList();
        var oldUsage = reopened.GetProperty("trajectory").GetProperty("generatorMetadata").EnumerateArray()
            .Select(g => g.GetProperty("chatModel").GetProperty("usage").GetProperty("responseId").GetString()).ToHashSet();
        var newUsage = snapshot.GetProperty("mainTrajectoryUpdate").GetProperty("generatorMetadatasUpdate").GetProperty("generatorMetadatas")
            .EnumerateArray().Count(g => !oldUsage.Contains(g.GetProperty("chatModel").GetProperty("usage").GetProperty("responseId").GetString()));

        var translator = new EngineStepTranslator("gemini-test");
        translator.MarkHistory(reopened);
        var envelopes = translator.Apply(snapshot);

        await Assert.That(reopened.GetProperty("numTotalSteps").GetInt32()).IsEqualTo(11);
        await Assert.That(steps.Count).IsEqualTo(16);
        await Assert.That(envelopes.Where(e => e.Kind == AcpEventKind.AssistantText).Select(e => e.Text ?? ""))
            .IsEquivalentTo([Response(steps[13]), Response(steps[15])], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(envelopes.Count(e => e.Kind == AcpEventKind.Usage)).IsEqualTo(newUsage);
        await Assert.That(envelopes.Count(e => e.Kind == AcpEventKind.TokenUsage)).IsEqualTo(newUsage);
        await Assert.That(newUsage).IsGreaterThan(0);
    }

    static string Response(JsonElement step) => step.GetProperty("plannerResponse").GetProperty("response").GetString()!;

    /// <summary>Work the restart cut off is in the reopened trajectory as a step still in progress or a call nothing
    /// answered; a conversation that settled has none, the live capture included.</summary>
    [Test]
    [Arguments("{'steps':[{'type':'CORTEX_STEP_TYPE_RUN_COMMAND','status':'CORTEX_STEP_STATUS_RUNNING'}]}", true)]
    [Arguments("{'steps':[{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE','status':'CORTEX_STEP_STATUS_DONE','plannerResponse':{'toolCalls':[{'id':'c1','name':'run_command'}]}}]}", true)]
    [Arguments("{'steps':[{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE','status':'CORTEX_STEP_STATUS_DONE','plannerResponse':{'toolCalls':[{'id':'c1','name':'run_command'}]}},{'type':'CORTEX_STEP_TYPE_RUN_COMMAND','status':'CORTEX_STEP_STATUS_DONE','metadata':{'toolCall':{'id':'c1'}}}]}", false)]
    public async Task Work_in_flight_at_the_restart_is_read_from_the_reopened_trajectory(string trajectory, bool inFlight) {
        var translator = new EngineStepTranslator(null);
        translator.MarkHistory(Update("{'trajectory':" + trajectory + "}"));

        await Assert.That(translator.HistoryHadWorkInFlight).IsEqualTo(inFlight);
    }

    /// <summary>Captured live: a command the engine moved to the background stays a RUNNING step, its call unanswered,
    /// while the cascade reads IDLE. Reopened like that, it is work the restart cut off.</summary>
    [Test]
    public async Task A_command_moved_to_the_background_is_work_in_flight() {
        var frames  = Frames("stream-background-result.jsonl").ToList();
        var planner = StepAt(frames[11], 9);
        var running = StepAt(frames[33], 10);
        await Assert.That(frames[33].GetProperty("status").GetString()).IsEqualTo("CASCADE_RUN_STATUS_IDLE");
        await Assert.That(running.GetProperty("taskDetails").TryGetProperty("movedToBackgroundAt", out _)).IsTrue();

        var translator = new EngineStepTranslator(null);
        translator.MarkHistory(JsonElement.Parse(
            "{\"trajectory\":{\"steps\":[" + planner.GetRawText() + "," + running.GetRawText() + "]}}"));

        await Assert.That(translator.HistoryHadWorkInFlight).IsTrue();
    }

    static JsonElement StepAt(JsonElement update, uint index) {
        var steps = update.GetProperty("mainTrajectoryUpdate").GetProperty("stepsUpdate");

        return steps.GetProperty("steps")[steps.GetProperty("indices").EnumerateArray().ToList().FindIndex(i => i.GetUInt32() == index)];
    }

    [Test]
    public async Task The_live_capture_had_no_work_in_flight() {
        var translator = new EngineStepTranslator(null);
        translator.MarkHistory(JsonElement.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Harness", "Antigravity", "Engine", "Fixtures", "resume-trajectory.json"))));

        await Assert.That(translator.HistoryHadWorkInFlight).IsFalse();
    }

    /// <summary>A tool step the restart cut off is history, whatever it ends as after the reload: the predecessor
    /// already recorded its call, and a cancel settles nothing for it.</summary>
    [Test]
    [Arguments("CORTEX_STEP_STATUS_CANCELED")]
    [Arguments("CORTEX_STEP_STATUS_DONE")]
    public async Task A_tool_step_running_when_the_restart_cut_it_off_is_never_answered_again(string endsAs) {
        var translator = new EngineStepTranslator(null);
        translator.MarkHistory(Reopened);
        const string call = "'metadata':{'toolCall':{'id':'cut-off','name':'run_command'}},'runCommand':{'exitCode':0,'combinedOutput':{'full':'x'}}";

        await Assert.That(translator.Apply(Steps((1, "{'type':'CORTEX_STEP_TYPE_RUN_COMMAND','status':'CORTEX_STEP_STATUS_RUNNING'," + call + "}")))).IsEmpty();
        await Assert.That(translator.Apply(Steps((1, "{'type':'CORTEX_STEP_TYPE_RUN_COMMAND','status':'" + endsAs + "'," + call + "}")), interrupting: true)).IsEmpty();
        await Assert.That(translator.SettleOpenCalls()).IsEmpty();
    }

    const string Perm = "'requestedInteraction':{'permission':{'resource':{'action':'command','target':'ls'}}}";

    /// <summary>A prompt in the reopened conversation was asked of the engine before it restarted, so it is never
    /// answered; a prompt the reopened engine asks itself still is.</summary>
    [Test]
    public async Task A_prompt_from_the_reopened_conversation_is_not_answered() {
        var translator = new EngineStepTranslator(null);
        translator.MarkHistory(Reopened);

        translator.Apply(StepFrame("CORTEX_STEP_STATUS_WAITING", "CORTEX_STEP_TYPE_GENERIC", Perm, index: 1));
        await Assert.That(translator.PendingPermissions).IsEmpty();

        translator.Apply(StepFrame("CORTEX_STEP_STATUS_WAITING", "CORTEX_STEP_TYPE_GENERIC", Perm, index: 2));
        await Assert.That(translator.PendingPermissions.Select(p => p.StepIndex)).IsEquivalentTo([2u]);
    }

    [Test]
    public async Task Each_step_emitted_once_despite_repeated_frames() {
        var frames     = Frames("stream-hosted.jsonl").ToList();
        var translator = new EngineStepTranslator(null);
        var first      = frames.SelectMany(translator.Apply).Count();
        var second     = frames.SelectMany(translator.Apply).Count();

        await Assert.That(first).IsEqualTo(8);
        await Assert.That(second).IsEqualTo(0);
    }

    [Test]
    public async Task Running_generic_step_is_silent_until_it_ends_as_its_final_type() {
        var translator = new EngineStepTranslator(null);
        const string Call = "'metadata':{'toolCall':{'id':'c1','name':'run_command','argumentsJson':'{}'}}";

        var running = translator.Apply(StepFrame("CORTEX_STEP_STATUS_RUNNING", "CORTEX_STEP_TYPE_GENERIC", Call));
        var done = translator.Apply(StepFrame("CORTEX_STEP_STATUS_ERROR", "CORTEX_STEP_TYPE_RUN_COMMAND",
            Call + ",'runCommand':{'exitCode':1,'combinedOutput':{'full':'Created At: x\\nCompleted At: y\\nCommand exited with code 1.\\n\\nboom'}}"));

        await Assert.That(running.Count).IsEqualTo(0);
        await Assert.That(done.Count).IsEqualTo(1);
        await Assert.That(done[0].ToolCallId).IsEqualTo("c1");
        await Assert.That(done[0].ToolIsError).IsTrue();
        await Assert.That(done[0].ToolResult).StartsWith("Command exited with code 1.");
    }

    /// <summary>The engine cancels a step both for a user's interrupt and for a denied permission, so only a cancel
    /// during an interrupt may read as one.</summary>
    [Test]
    [Arguments(true, "[Request interrupted by user for tool use]", true)]
    [Arguments(false, "partial", false)]
    public async Task Canceled_command_reads_as_interrupted_only_while_interrupting(bool interrupting, string result, bool isError) {
        var translator = new EngineStepTranslator(null);

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_CANCELED", "CORTEX_STEP_TYPE_RUN_COMMAND",
            "'metadata':{'toolCall':{'id':'c5','name':'run_command','argumentsJson':'{}'}},'runCommand':{'combinedOutput':{'full':'partial'}}"),
            interrupting);

        await Assert.That(envelopes.Count).IsEqualTo(1);
        await Assert.That((envelopes[0].ToolCallId, envelopes[0].ToolResult, envelopes[0].ToolIsError)).IsEqualTo(("c5", result, isError));
    }

    [Test]
    public async Task Settling_open_calls_interrupts_only_the_calls_without_a_result() {
        var translator = new EngineStepTranslator(null);
        translator.Apply(Update("{'mainTrajectoryUpdate':{'stepsUpdate':{'indices':[1],'steps':[{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE',"
                              + "'status':'CORTEX_STEP_STATUS_DONE','plannerResponse':{'toolCalls':[{'id':'a','name':'run_command','argumentsJson':'{}'},"
                              + "{'id':'b','name':'run_command','argumentsJson':'{}'}]}}]}}}"));
        translator.Apply(StepFrame("CORTEX_STEP_STATUS_DONE", "CORTEX_STEP_TYPE_RUN_COMMAND",
            "'metadata':{'toolCall':{'id':'a','name':'run_command'}},'runCommand':{'exitCode':0}", index: 2));

        var settled = translator.SettleOpenCalls();

        await Assert.That(settled.Select(e => (e.Kind, e.ToolCallId, e.ToolResult, e.ToolIsError)))
            .IsEquivalentTo([(AcpEventKind.ToolResult, (string?)"b", (string?)"[Request interrupted by user for tool use]", true)]);
        await Assert.That(translator.SettleOpenCalls().Count).IsEqualTo(0);
    }

    /// <summary>A later frame or a resubscribe snapshot can still report the step of a call the interrupt settled.</summary>
    [Test]
    [Arguments("CORTEX_STEP_STATUS_CANCELED")]
    [Arguments("CORTEX_STEP_STATUS_DONE")]
    public async Task A_settled_call_gets_no_second_result(string status) {
        var translator = new EngineStepTranslator(null);
        translator.Apply(Update("{'mainTrajectoryUpdate':{'stepsUpdate':{'indices':[1],'steps':[{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE',"
                              + "'status':'CORTEX_STEP_STATUS_DONE','plannerResponse':{'toolCalls':[{'id':'a','name':'run_command','argumentsJson':'{}'}]}}]}}}"));
        var settled = translator.SettleOpenCalls();

        var late = translator.Apply(StepFrame(status, "CORTEX_STEP_TYPE_RUN_COMMAND",
            "'metadata':{'toolCall':{'id':'a','name':'run_command'}},'runCommand':{'exitCode':0}", index: 2));

        await Assert.That(settled.Count).IsEqualTo(1);
        await Assert.That(late.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Unlisted_tool_type_still_settles_its_call() {
        var translator = new EngineStepTranslator(null);

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_DONE", "CORTEX_STEP_TYPE_LIST_DIRECTORY",
            "'metadata':{'toolCall':{'id':'c9','name':'list_dir','argumentsJson':'{}'}},'listDirectory':{'content':'a.txt'}"));

        await Assert.That(envelopes.Count).IsEqualTo(1);
        await Assert.That(envelopes[0].Kind).IsEqualTo(AcpEventKind.ToolResult);
        await Assert.That(envelopes[0].ToolCallId).IsEqualTo("c9");
        await Assert.That(envelopes[0].ToolResult).IsEqualTo("a.txt");
    }

    [Test]
    public async Task Terminal_tool_step_without_call_id_is_emitted_when_a_later_frame_has_it() {
        var translator = new EngineStepTranslator(null);

        var first  = translator.Apply(StepFrame("CORTEX_STEP_STATUS_DONE", "CORTEX_STEP_TYPE_VIEW_FILE", "'viewFile':{'content':'x'}"));
        var second = translator.Apply(StepFrame("CORTEX_STEP_STATUS_DONE", "CORTEX_STEP_TYPE_VIEW_FILE",
            "'metadata':{'toolCall':{'id':'c2','name':'read_file'}},'viewFile':{'content':'x'}"));

        await Assert.That(first.Count).IsEqualTo(0);
        await Assert.That(second.Count).IsEqualTo(1);
        await Assert.That(second[0].ToolCallId).IsEqualTo("c2");
    }

    [Test]
    public async Task Review_fixture_surfaces_waiting_command_permission() {
        var translator = new EngineStepTranslator(null);
        Play(translator, "stream-review.jsonl");

        await Assert.That(translator.PendingPermissions.Count).IsEqualTo(1);
        await Assert.That(translator.PendingPermissions[0])
            .IsEqualTo(new PendingPermission(4, "command", "touch /tmp/ls-spike-reviewer.txt"));
    }

    [Test]
    public async Task Permission_clears_once_the_step_leaves_waiting() {
        var translator = new EngineStepTranslator(null);
        translator.Apply(StepFrame("CORTEX_STEP_STATUS_WAITING", "CORTEX_STEP_TYPE_GENERIC", Perm, index: 3));
        var waiting = translator.PendingPermissions.Count;

        translator.Apply(StepFrame("CORTEX_STEP_STATUS_RUNNING", "CORTEX_STEP_TYPE_GENERIC", "'generic':{}", index: 3));

        await Assert.That(waiting).IsEqualTo(1);
        await Assert.That(translator.PendingPermissions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Error_step_becomes_visible_text() {
        var translator = new EngineStepTranslator(null);

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_DONE", "CORTEX_STEP_TYPE_ERROR_MESSAGE",
            "'errorMessage':{'error':{'userErrorMessage':'Quota exhausted'}}"));

        await Assert.That(envelopes.Count).IsEqualTo(1);
        await Assert.That(envelopes[0].Kind).IsEqualTo(AcpEventKind.AssistantText);
        await Assert.That(envelopes[0].Text).IsEqualTo("Quota exhausted");
        await Assert.That(envelopes[0].ToolIsError).IsFalse();
    }

    [Test]
    public async Task Idle_status_read_from_update() {
        var translator = new EngineStepTranslator(null);
        var frames     = Frames("stream-hosted.jsonl").ToList();

        translator.Apply(frames[1]);
        var running = translator.RunStatus;
        translator.Apply(frames[^1]);

        await Assert.That(running).IsEqualTo("CASCADE_RUN_STATUS_RUNNING");
        await Assert.That(translator.RunStatus).IsEqualTo("CASCADE_RUN_STATUS_IDLE");
    }

    /// <summary>The shape a denied reviewer command ends in: no output, and the reason only in shortError/fullError.</summary>
    [Test]
    public async Task Denied_command_result_carries_the_engine_error_text() {
        var translator = new EngineStepTranslator(null);

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_ERROR", "CORTEX_STEP_TYPE_RUN_COMMAND",
            "'metadata':{'toolCall':{'id':'c4','name':'run_command','argumentsJson':'{}'}},"
          + "'error':{'shortError':'permission check failed for unsandboxed \\'touch m.txt\\': user denied permission to run command',"
          + "'fullError':'full reason'},"
          + "'runCommand':{'commandLine':'touch m.txt','proposedCommandLine':'touch m.txt','blocking':true,'combinedOutput':{}}"));

        await Assert.That(envelopes.Count).IsEqualTo(1);
        await Assert.That(envelopes[0].ToolIsError).IsTrue();
        await Assert.That(envelopes[0].ToolResult).StartsWith("permission check failed for unsandboxed");
    }

    [Test]
    public async Task Error_result_falls_back_to_the_full_error() {
        var translator = new EngineStepTranslator(null);

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_ERROR", "CORTEX_STEP_TYPE_VIEW_FILE",
            "'metadata':{'toolCall':{'id':'c5','name':'read_file'}},'error':{'fullError':'denied read'}"));

        await Assert.That(envelopes[0].ToolResult).IsEqualTo("denied read");
    }

    [Test]
    [Arguments("'actionSpec':{'createFile':{'path':{'absoluteUri':'file:///work/src/hello.txt'}}},"
             + "'actionResult':{'edit':{'absoluteUri':'file:///work/src/hello.txt','createFile':true}},'diffStats':{'additions':1}",
               "Created src/hello.txt (+1)")]
    [Arguments("'actionResult':{'edit':{'absoluteUri':'file:///work/a.cs'}},'diffStats':{'additions':3,'deletions':2}",
               "Edited a.cs (+3 −2)")]
    [Arguments("'actionResult':{'edit':{'absoluteUri':'file:///elsewhere/b.cs'}},'diffStats':{'additions':1}",
               "Edited b.cs (+1 −0)")]
    [Arguments("'actionSpec':{}", "Applied a code change")]
    public async Task Code_action_result_summarises_the_change(string payload, string expected) {
        var translator = new EngineStepTranslator(null, cwd: "/work");

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_DONE", "CORTEX_STEP_TYPE_CODE_ACTION",
            "'metadata':{'toolCall':{'id':'c6','name':'write_file'}},'codeAction':{" + payload + "}"));

        await Assert.That(envelopes[0].ToolResult).IsEqualTo(expected);
        await Assert.That(envelopes[0].ToolIsError).IsFalse();
    }

    /// <summary>A code change the engine canceled without an interrupt, after a denied permission for one, was never
    /// made, so it must not read as applied.</summary>
    [Test]
    [Arguments("")]
    [Arguments(",'resultString':'Edited a.cs'")]
    public async Task A_canceled_code_change_reads_as_not_applied(string text) {
        var translator = new EngineStepTranslator(null, cwd: "/work");

        var envelopes = translator.Apply(StepFrame("CORTEX_STEP_STATUS_CANCELED", "CORTEX_STEP_TYPE_CODE_ACTION",
            "'metadata':{'toolCall':{'id':'c7','name':'write_file'}},'codeAction':{'actionResult':{'edit':{'absoluteUri':'file:///work/a.cs'}},'diffStats':{'additions':3}" + text + "}"));

        await Assert.That((envelopes[0].ToolResult, envelopes[0].ToolIsError)).IsEqualTo(("The code change was not applied", false));
    }

    const string Good = "{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE','status':'CORTEX_STEP_STATUS_DONE','plannerResponse':{'response':'ok'}}";
    const string Done = "'status':'CORTEX_STEP_STATUS_DONE','metadata':{'toolCall':{'id':'c1'}}";
    const string Main = "{'status':'CASCADE_RUN_STATUS_RUNNING','mainTrajectoryUpdate':";

    /// <summary>The app updates itself with no version floor, so a shape this code never saw costs at most the step
    /// or usage entry it is in: a well-formed step beside it still comes through, and nothing throws.</summary>
    [Test]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1,2],'steps':[{'type':'CORTEX_STEP_TYPE_FOO__BAR'," + Done + "}," + Good + "]}}}", 2)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1,2],'steps':[{'type':'CORTEX_STEP_TYPE_FOO_'," + Done + "}," + Good + "]}}}", 2)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1,2],'steps':[{'type':'CORTEX_STEP_TYPE_CODE_ACTION'," + Done
             + ",'codeAction':{'actionResult':{'edit':{'absoluteUri':'file:///work/a.cs'}},'diffStats':{'additions':{},'deletions':1.5}}}," + Good + "]}}}", 2)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1,2],'steps':[{'type':'CORTEX_STEP_TYPE_RUN_COMMAND'," + Done + ",'runCommand':{'exitCode':1.5}}," + Good + "]}}}", 2)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1,2],'steps':[{'type':'CORTEX_STEP_TYPE_PLANNER_RESPONSE','status':'CORTEX_STEP_STATUS_DONE','plannerResponse':'x'}," + Good + "]}}}", 1)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1,2],'steps':['oops'," + Good + "]}}}", 1)]
    [Arguments(Main + "{'stepsUpdate':{'indices':5,'steps':[" + Good + "]}}}", 0)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1],'steps':{}}}}", 0)]
    [Arguments(Main + "{'stepsUpdate':'x'}}", 0)]
    [Arguments(Main + "'x'}", 0)]
    [Arguments(Main + "{'generatorMetadatasUpdate':{'generatorMetadatas':7}}}", 0)]
    [Arguments(Main + "{'generatorMetadatasUpdate':{'generatorMetadatas':['x',{'chatModel':{'usage':{'responseId':'r1','inputTokens':{}}}}]}}}", 1)]
    [Arguments(Main + "{'generatorMetadatasUpdate':{'generatorMetadatas':[{'chatModel':{'usage':{'responseId':'r2','inputTokens':true}}}]}}}", 1)]
    [Arguments(Main + "{'stepsUpdate':{'indices':[1],'steps':[" + Good + "]},'generatorMetadatasUpdate':{'generatorMetadatas':["
             + "{'chatModel':{'usage':{'responseId':'\\ud800'}}},{'chatModel':{'usage':{'responseId':'r3','inputTokens':'4'}}}]}}}", 2)]
    [Arguments("5", 0)]
    public async Task An_unexpected_shape_skips_only_what_it_is_in(string frame, int expected) {
        var translator = new EngineStepTranslator(null, cwd: "/work");

        var envelopes = translator.Apply(Update(frame));

        await Assert.That(envelopes.Count).IsEqualTo(expected);
    }

    [Test]
    public async Task An_unexpected_shape_is_logged_once_and_later_frames_still_translate() {
        var logger     = new CapturingLogger();
        var translator = new EngineStepTranslator(null, logger: logger);

        translator.Apply(Update(Main + "{'stepsUpdate':{'indices':5,'steps':[]}}}"));
        translator.Apply(Update(Main + "{'stepsUpdate':{'indices':5,'steps':[]}}}"));
        var later = translator.Apply(Update(Main + "{'stepsUpdate':{'indices':[1],'steps':[" + Good + "]}}}"));

        await Assert.That(logger.Warnings.Count).IsEqualTo(1);
        await Assert.That(later.Single().Text).IsEqualTo("ok");
    }

    /// <summary>A conversation with no steps yet opens its stream with an empty stepsUpdate: a valid shape, so it must
    /// not spend the one warning a real shape error needs.</summary>
    [Test]
    public async Task An_empty_steps_update_is_not_a_shape_error() {
        var logger     = new CapturingLogger();
        var translator = new EngineStepTranslator(null, logger: logger);
        var opening    = Frames("stream-hosted.jsonl").First();

        await Assert.That(opening.GetProperty("mainTrajectoryUpdate").GetProperty("stepsUpdate").EnumerateObject().Count()).IsEqualTo(0);
        await Assert.That(translator.Apply(opening)).IsEmpty();
        await Assert.That(logger.Warnings).IsEmpty();

        translator.Apply(Update(Main + "{'stepsUpdate':{'indices':5,'steps':[]}}}"));
        await Assert.That(logger.Warnings.Count).IsEqualTo(1);
    }
}
