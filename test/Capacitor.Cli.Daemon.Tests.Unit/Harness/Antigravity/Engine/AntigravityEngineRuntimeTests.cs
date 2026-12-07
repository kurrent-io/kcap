using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class AntigravityEngineRuntimeTests {
    static readonly EnginePermissionPolicy Hosted = new(true, new HashSet<string>());

    static readonly EnginePermissionPolicy Reviewer = new(
        false,
        new HashSet<string>(StringComparer.Ordinal) { AntigravityReviewerPermissions.Rule("kcap-flow-result", "submit_review_result") });

    static AntigravityEngineRuntime Runtime(
            FakeEngineProcess       proc,
            FakeEngineClient        client,
            EnginePermissionPolicy? policy = null,
            TimeProvider?           time   = null
        ) =>
        new(proc, client, "cascade-1", "MODEL_ID", "gemini-pro", "/work", policy ?? Hosted,
            NullLogger.Instance, time ?? new FakeTimeProvider(), onDisposed: null, journal: null);

    static async Task<AcpEventEnvelope> Next(AntigravityEngineRuntime rt) {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        return await rt.Envelopes.ReadAsync(guard.Token);
    }

    static async Task Idle(AntigravityEngineRuntime rt) {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rt.WaitForTurnIdleAsync(guard.Token);
    }

    /// <summary>Advances fake time until <paramref name="done"/> holds; a timer the runtime registers late still fires on a later step.</summary>
    static async Task Drive(FakeTimeProvider time, Func<bool> done) {
        var wall = Stopwatch.StartNew();

        while (!done()) {
            if (wall.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Condition never held.");

            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }
    }

    static JsonElement Permission(JsonElement interaction) => interaction.GetProperty("interaction").GetProperty("permission");

    [Test]
    public async Task Hosted_turn_forwards_user_message_then_assistant_text() {
        var client  = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream  = await client.NextSubscription();

        await Assert.That(client.LastSubscribeBody!.Value.GetProperty("conversationId").GetString()).IsEqualTo("cascade-1");
        await Assert.That(client.LastSubscribeBody!.Value.GetProperty("subscriberId").GetString()).IsEqualTo("kcap");

        var started = await Next(rt);
        await Assert.That((started.Kind, started.Cwd, started.Model, started.RawSessionId))
            .IsEqualTo((AcpEventKind.SessionStarted, "/work", "gemini-pro", "cascade-1"));
        await Assert.That(rt.Reopened).IsFalse();

        var dispatch = Guid.NewGuid();
        await await rt.SendDispatchedInputAsync("hello", dispatch);

        var sent = await client.NextCall("SendUserCascadeMessage");
        await Assert.That(sent.GetProperty("items")[0].GetProperty("text").GetString()).IsEqualTo("hello");
        await Assert.That(sent.GetProperty("cascadeConfig").GetProperty("plannerConfig").GetProperty("requestedModel").GetProperty("model").GetString())
            .IsEqualTo("MODEL_ID");

        var user = await Next(rt);
        await Assert.That((user.Kind, user.Text, user.DispatchId)).IsEqualTo((AcpEventKind.UserMessage, "hello", (Guid?)dispatch));

        // An IDLE before the turn has been seen running is the subscription's snapshot, not the turn ending.
        // The second frame's envelope proves the first frame's status was fully handled.
        stream.TryWrite(EngineFrames.Planner(1, "early", status: "IDLE"));
        stream.TryWrite(EngineFrames.Planner(2, "still early", status: "IDLE"));
        await Assert.That((await Next(rt)).Text).IsEqualTo("early");
        await Assert.That((await Next(rt)).Text).IsEqualTo("still early");
        var idle = rt.WaitForTurnIdleAsync(CancellationToken.None);
        await Assert.That(idle.IsCompleted).IsFalse();

        stream.TryWrite(EngineFrames.Planner(3, "hi there"));
        var reply = await Next(rt);
        await Assert.That((reply.Kind, reply.Text)).IsEqualTo((AcpEventKind.AssistantText, "hi there"));
        await Assert.That(idle.IsCompleted).IsFalse();

        stream.TryWrite(EngineFrames.Status("IDLE"));
        await Idle(rt);
        await Assert.That(rt.HasExited).IsFalse();
    }

    /// <summary>A resumed runtime is a reopened session: it announces itself with a note instead of a session start,
    /// holds every turn until the orchestrator has seen the server record that note, and then records its turn's
    /// output even from a late first frame that carries it beside the reopened conversation.</summary>
    [Test]
    public async Task A_resumed_runtime_holds_its_turn_until_released_and_records_none_of_the_history() {
        var client  = new FakeEngineClient();
        var release = new StrongBox<bool>();
        var early   = new StrongBox<bool>();
        client.Handler = (method, _, _) => {
            if (method == "SendUserCascadeMessage" && !Volatile.Read(ref release.Value)) early.Value = true;
            return FakeEngineClient.Default(method);
        };
        await using var rt = new AntigravityEngineRuntime(
            new FakeEngineProcess(), client, "cascade-1", "MODEL_ID", "gemini-pro", "/work", Hosted,
            NullLogger.Instance, new FakeTimeProvider(), onDisposed: null, journal: null,
            history: EngineFrames.Json("""{"numTotalSteps":1,"trajectory":{"trajectoryId":"t1"}}"""));
        var stream = await client.NextSubscription();

        await Assert.That(rt.Reopened).IsTrue();
        await Assert.That((await Next(rt)).Kind).IsEqualTo(AcpEventKind.SystemNote);

        var written = rt.SendUserInputAndWaitForWriteAsync("carry on");
        // A full engine round trip on the stream's side, so a turn the hold failed to stop has had its chance to go out.
        stream.TryWrite(EngineFrames.Json("""
            {"update":{"status":"CASCADE_RUN_STATUS_IDLE","mainTrajectoryUpdate":{"stepsUpdate":{"indices":[5],"steps":[
              {"type":"CORTEX_STEP_TYPE_GENERIC","status":"CORTEX_STEP_STATUS_WAITING","requestedInteraction":{"permission":{"resource":{"action":"command","target":"ls"}}}}]}}}}
            """));
        await client.NextCall("HandleCascadeUserInteraction");

        Volatile.Write(ref release.Value, true);
        rt.ReleaseFirstTurn();
        await written.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(early.Value).IsFalse();
        await Assert.That((await Next(rt)).Text).IsEqualTo("carry on");

        stream.TryWrite(EngineFrames.Json("""
            {"update":{"status":"CASCADE_RUN_STATUS_RUNNING","mainTrajectoryUpdate":{"stepsUpdate":{"indices":[0,1],"steps":[
              {"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"response":"old answer"}},
              {"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"response":"nudge reply"}}]}}}}
            """));

        await Assert.That((await Next(rt)).Text).IsEqualTo("nudge reply");
    }

    /// <summary>A resumed runtime reports work the restart cut off, so a resume that would come back silent nudges the
    /// agent; a fresh runtime never does.</summary>
    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task A_resumed_runtime_reports_the_work_the_restart_cut_off(bool resumed, bool lost) {
        var history = EngineFrames.Json("""{"trajectory":{"trajectoryId":"t1","steps":[{"type":"CORTEX_STEP_TYPE_RUN_COMMAND","status":"CORTEX_STEP_STATUS_RUNNING"}]}}""");
        await using var rt = new AntigravityEngineRuntime(
            new FakeEngineProcess(), new FakeEngineClient(), "cascade-1", "MODEL_ID", "gemini-pro", "/work", Hosted,
            NullLogger.Instance, new FakeTimeProvider(), onDisposed: null, journal: null, history: resumed ? history : null);

        await Assert.That(rt.LostWorkAtResume).IsEqualTo(lost);
    }

    [Test]
    public async Task Reviewer_denies_unlisted_permission_and_turn_settles() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client, Reviewer);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("review");

        stream.TryWrite(EngineFrames.Waiting(3, "command", "touch /tmp/x"));
        var answer = Permission(await client.NextCall("HandleCascadeUserInteraction"));
        await Assert.That(answer.GetProperty("allow").GetBoolean()).IsFalse();
        await Assert.That(answer.GetProperty("userDenyInstruction").GetString()).IsEqualTo("Not permitted for this agent.");

        // The engine re-sends a waiting step on later frames; it is answered once.
        stream.TryWrite(EngineFrames.Waiting(3, "command", "touch /tmp/x"));
        stream.TryWrite(EngineFrames.Canceled(3));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await Idle(rt);

        await Assert.That(client.Log.Count(m => m == "HandleCascadeUserInteraction")).IsEqualTo(1);
    }

    [Test]
    public async Task Allowed_mcp_permission_is_answered_allow() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client, Reviewer);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("review");

        stream.TryWrite(EngineFrames.Waiting(5, "mcp", "kcap-flow-result/submit_review_result"));
        var interaction = await client.NextCall("HandleCascadeUserInteraction");

        await Assert.That(interaction.GetProperty("interaction").GetProperty("stepIndex").GetUInt32()).IsEqualTo(5u);
        await Assert.That(Permission(interaction).GetProperty("allow").GetBoolean()).IsTrue();
        await Assert.That(Permission(interaction).TryGetProperty("userDenyInstruction", out _)).IsFalse();
    }

    [Test]
    public async Task Terminate_cancels_then_kills_process_tree() {
        var log    = new List<string>();
        var proc   = new FakeEngineProcess(log);
        var client = new FakeEngineClient(log);
        await using var rt = Runtime(proc, client);
        await client.NextSubscription();

        await rt.TerminateAsync();
        await rt.TerminateAsync();

        await Assert.That(log).IsEquivalentTo(new[] { "CancelCascadeInvocation", "terminate" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rt.HasExited).IsTrue();
        await Assert.That(rt.ExitCode).IsEqualTo(0);
    }

    /// <summary>The bound's timer exists before the cancel call is made, so advancing after the call is seen cannot
    /// race it.</summary>
    [Test]
    public async Task Terminate_kills_the_tree_when_cancel_never_answers() {
        var time   = new FakeTimeProvider();
        var proc   = new FakeEngineProcess();
        var client = new FakeEngineClient { Handler = async (_, _, ct) => {
            await Task.Delay(Timeout.Infinite, ct);
            return default;
        } };
        await using var rt = Runtime(proc, client, time: time);

        var terminate = rt.TerminateAsync();
        await client.NextCall("CancelCascadeInvocation");

        time.Advance(TimeSpan.FromMilliseconds(1900));
        await Assert.That(terminate.IsCompleted).IsFalse();

        time.Advance(TimeSpan.FromMilliseconds(100));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await terminate.WaitAsync(guard.Token);

        await Assert.That(proc.Terminations).IsEqualTo(1);
    }

    static async Task<AcpEventEnvelope> NextOf(AntigravityEngineRuntime rt, string kind) {
        while (true) {
            var env = await Next(rt);
            if (env.Kind == kind) return env;
        }
    }

    [Test]
    public async Task Escape_mid_turn_cancels_the_cascade_and_the_turn_ends_with_its_open_call_interrupted() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("sleep 120");

        stream.TryWrite(EngineFrames.CommandCall(1, "call-1"));
        await Assert.That((await NextOf(rt, AcpEventKind.ToolCall)).ToolCallId).IsEqualTo("call-1");
        var idle = rt.WaitForTurnIdleAsync(CancellationToken.None);

        await rt.SendSpecialKeyAsync("Escape");

        var cancel = await client.NextCall("CancelCascadeInvocation");
        await Assert.That(cancel.GetProperty("cascadeId").GetString()).IsEqualTo("cascade-1");
        await Assert.That(idle.IsCompleted).IsFalse();

        stream.TryWrite(EngineFrames.Status("IDLE"));
        var settled = await NextOf(rt, AcpEventKind.ToolResult);
        await Assert.That((settled.ToolCallId, settled.ToolResult, settled.ToolIsError))
            .IsEqualTo(("call-1", "[Request interrupted by user for tool use]", true));
        await Idle(rt);
        await Assert.That(rt.HasExited).IsFalse();

        await rt.SendUserInputAndWaitForWriteAsync("next");
        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(2);
    }

    /// <summary>The subscription's snapshot can report IDLE before RUNNING; once the engine acknowledged the cancel,
    /// an IDLE is the cancel landing and must end the turn.</summary>
    [Test]
    public async Task An_acknowledged_cancel_ends_the_turn_on_idle_even_before_running_was_seen() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("work");

        await rt.SendSpecialKeyAsync("escape");
        stream.TryWrite(EngineFrames.Status("IDLE"));

        await Idle(rt);
        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task Escape_while_idle_calls_nothing() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        await client.NextSubscription();

        await rt.SendSpecialKeyAsync("Escape");

        await Assert.That(client.CallCount("CancelCascadeInvocation")).IsEqualTo(0);
        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task A_failed_interrupt_leaves_the_turn_running_and_the_agent_alive() {
        var client = new FakeEngineClient {
            Handler = (method, _, _) => method == "CancelCascadeInvocation"
                ? Task.FromException<JsonElement>(new IOException("reset"))
                : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("work");
        stream.TryWrite(EngineFrames.Status("RUNNING"));

        await rt.SendSpecialKeyAsync("Escape");

        var idle = rt.WaitForTurnIdleAsync(CancellationToken.None);
        await Assert.That(client.CallCount("CancelCascadeInvocation")).IsEqualTo(1);
        await Assert.That(idle.IsCompleted).IsFalse();
        await Assert.That(rt.HasExited).IsFalse();

        stream.TryWrite(EngineFrames.Status("IDLE"));
        await Idle(rt);
        await Assert.That(rt.HasExited).IsFalse();
    }

    /// <summary>The cancel names the cascade, so a turn that ended while its cancel was out must hold the next turn
    /// back until the cancel returns; and the next turn's cancelled step is an ordinary result, not an interrupt.</summary>
    [Test]
    public async Task The_next_turn_waits_for_an_outstanding_cancel_and_reads_its_cancelled_steps_as_ordinary() {
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancels = 0;
        var client  = new FakeEngineClient {
            // Only the interrupt's cancel is held, so the dispose's own cancel cannot hang a failing run.
            Handler = (method, _, _) => method == "CancelCascadeInvocation" && Interlocked.Increment(ref cancels) == 1
                ? release.Task
                : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("first");
        stream.TryWrite(EngineFrames.Status("RUNNING"));

        var escape = rt.SendSpecialKeyAsync("Escape");
        await client.NextCall("CancelCascadeInvocation");
        stream.TryWrite(EngineFrames.Status("IDLE"));
        var second = rt.SendUserInputAndWaitForWriteAsync("second");

        await Task.Delay(200);
        var sentWhileCancelling = client.CallCount("SendUserCascadeMessage");
        release.TrySetResult(EngineFrames.Json("{}"));
        await Assert.That(sentWhileCancelling).IsEqualTo(1);

        await escape;
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        stream.TryWrite(EngineFrames.CommandCall(4, "call-2"));
        stream.TryWrite(EngineFrames.CommandResult(5, "call-2", "CANCELED", "partial"));

        var result = await NextOf(rt, AcpEventKind.ToolResult);
        await Assert.That((result.ToolCallId, result.ToolResult, result.ToolIsError)).IsEqualTo(("call-2", "partial", false));
    }

    /// <summary>The first answer fails before the Escape, so the retry after its backoff is the one that meets the
    /// landed cancel; the 1 s timer is that backoff.</summary>
    [Test]
    public async Task A_permission_answer_failing_after_the_cancel_landed_does_not_fail_the_agent() {
        var time   = new TimerCountingTimeProvider();
        var client = new FakeEngineClient {
            Handler = (method, _, _) => method == "HandleCascadeUserInteraction"
                ? Task.FromException<JsonElement>(new IOException("step cancelled"))
                : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client, Reviewer, time);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("review");
        stream.TryWrite(EngineFrames.Status("RUNNING"));
        stream.TryWrite(EngineFrames.Waiting(3, "command", "sleep 120"));
        await time.WaitForTimer(TimeSpan.FromSeconds(1));

        await rt.SendSpecialKeyAsync("Escape");
        time.Advance(TimeSpan.FromSeconds(1));
        await client.NextCall("HandleCascadeUserInteraction");
        await client.NextCall("HandleCascadeUserInteraction");
        stream.TryWrite(EngineFrames.Status("IDLE"));

        await Idle(rt);
        await Assert.That(rt.HasExited).IsFalse();
        await Assert.That(client.CallCount("HandleCascadeUserInteraction")).IsEqualTo(2);
    }

    /// <summary>A cancel still out may fail, so an answer failing meanwhile is retried rather than settled: settling
    /// it would leave the prompt unanswered, holding the turn forever.</summary>
    [Test]
    public async Task A_permission_answer_failing_while_the_cancel_is_out_is_retried_when_the_cancel_fails() {
        var time       = new TimerCountingTimeProvider();
        var answerGate = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelGate = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answers    = 0;
        var cancels    = 0;
        var client     = new FakeEngineClient {
            Handler = (method, _, _) => method switch {
                "HandleCascadeUserInteraction" when Interlocked.Increment(ref answers) == 1 => answerGate.Task,
                "CancelCascadeInvocation" when Interlocked.Increment(ref cancels) == 1      => cancelGate.Task,
                _                                                                           => FakeEngineClient.Default(method),
            },
        };
        await using var rt = Runtime(new FakeEngineProcess(), client, Reviewer, time);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("review");
        stream.TryWrite(EngineFrames.Status("RUNNING"));
        stream.TryWrite(EngineFrames.Waiting(3, "command", "sleep 120"));
        await client.NextCall("HandleCascadeUserInteraction");

        var escape = rt.SendSpecialKeyAsync("Escape");
        await client.NextCall("CancelCascadeInvocation");
        answerGate.TrySetException(new IOException("reset"));
        await time.WaitForTimer(TimeSpan.FromSeconds(1));
        cancelGate.TrySetException(new IOException("reset"));
        await escape;

        time.Advance(TimeSpan.FromSeconds(1));
        await client.NextCall("HandleCascadeUserInteraction");

        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task An_escape_before_the_engine_accepts_the_message_cancels_once_it_does() {
        var accept = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeEngineClient {
            Handler = (method, _, _) => method == "SendUserCascadeMessage" ? accept.Task : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);
        await client.NextSubscription();
        var written = rt.SendUserInputAndWaitForWriteAsync("work");
        await client.NextCall("SendUserCascadeMessage");

        await rt.SendSpecialKeyAsync("Escape");
        await Assert.That(client.CallCount("CancelCascadeInvocation")).IsEqualTo(0);

        accept.TrySetResult(EngineFrames.Json("{}"));
        await written;
        await client.NextCall("CancelCascadeInvocation");
    }

    /// <summary>An IDLE the engine sends before it answers the cancel ends nothing on its own, since no run was seen;
    /// once the cancel lands it is the turn's end, and the engine sends no other.</summary>
    [Test]
    public async Task An_escape_whose_idle_arrives_before_the_cancel_reply_ends_the_turn() {
        var cancel = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeEngineClient {
            Handler = (method, _, ct) => method == "CancelCascadeInvocation" ? cancel.Task.WaitAsync(ct) : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);

        try {
            var stream = await client.NextSubscription();
            await rt.SendUserInputAndWaitForWriteAsync("work");

            var escape = rt.SendSpecialKeyAsync("Escape");
            await client.NextCall("CancelCascadeInvocation");
            stream.TryWrite(EngineFrames.Planner(1, "stopping", status: "IDLE"));
            await NextOf(rt, AcpEventKind.AssistantText);

            cancel.TrySetResult(EngineFrames.Json("{}"));
            await escape.WaitAsync(TimeSpan.FromSeconds(10));

            await Idle(rt);
        } finally {
            cancel.TrySetResult(EngineFrames.Json("{}"));
        }
    }

    /// <summary>The engine runs a long command in the background: the turn ends while it runs, and its result
    /// arrives later. An ordinary turn end must leave that call open for it.</summary>
    [Test]
    public async Task A_command_still_running_at_an_ordinary_turn_end_keeps_its_call_open_for_its_result() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("build");
        stream.TryWrite(EngineFrames.CommandCall(1, "bg-1"));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await Idle(rt);

        stream.TryWrite(EngineFrames.CommandResult(2, "bg-1", "DONE", "built"));

        var result = await NextOf(rt, AcpEventKind.ToolResult);
        await Assert.That((result.ToolCallId, result.ToolResult, result.ToolIsError)).IsEqualTo(("bg-1", "built", false));
    }

    /// <summary>An engine holding a prompt sends no further frames, so the retry cannot wait for one.</summary>
    [Test]
    public async Task A_failed_permission_answer_is_retried_without_another_frame() {
        var time     = new FakeTimeProvider();
        var failures = 1;
        var client   = new FakeEngineClient();
        client.Handler = (method, _, _) =>
            method == "HandleCascadeUserInteraction" && Interlocked.Decrement(ref failures) >= 0
                ? Task.FromException<JsonElement>(new IOException("reset"))
                : FakeEngineClient.Default(method);
        await using var rt = Runtime(new FakeEngineProcess(), client, Reviewer, time);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("review");

        stream.TryWrite(EngineFrames.Waiting(3, "command", "touch /tmp/x"));
        await client.NextCall("HandleCascadeUserInteraction");
        await Drive(time, () => client.CallCount("HandleCascadeUserInteraction") == 2);

        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_permission_answer_that_never_succeeds_fails_the_agent(bool wedged) {
        var time   = new FakeTimeProvider();
        var client = new FakeEngineClient();
        client.Handler = (method, _, _) =>
            method != "HandleCascadeUserInteraction" ? FakeEngineClient.Default(method)
          : wedged                                   ? new TaskCompletionSource<JsonElement>().Task
          :                                            Task.FromException<JsonElement>(new IOException("reset"));
        await using var rt = Runtime(new FakeEngineProcess(), client, Reviewer, time);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("review");

        stream.TryWrite(EngineFrames.Waiting(3, "command", "touch /tmp/x"));
        var exited = rt.WaitForExitAsync();
        await Drive(time, () => exited.IsCompleted);

        await Assert.That(rt.ExitCode).IsEqualTo(1);
        await Idle(rt);
    }

    [Test]
    public async Task A_turn_worker_crash_fails_the_agent() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        rt.ActivityClock = new AgentActivityClock(new FakeTimeProvider()) { OnTurnAttestedChanged = () => throw new InvalidOperationException("clock") };

        var written = rt.SendUserInputAndWaitForWriteAsync("go");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rt.WaitForExitAsync().WaitAsync(guard.Token);

        await Assert.That(rt.ExitCode).IsEqualTo(1);
        await Assert.ThrowsAsync<Exception>(async () => await written.WaitAsync(guard.Token));
    }

    [Test]
    public async Task Stream_drop_with_process_alive_reconnects_once() {
        var time   = new FakeTimeProvider();
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        var first = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("go");

        first.TryWrite(EngineFrames.Status("RUNNING"));
        first.TryComplete();
        await Drive(time, () => client.SubscriptionCount == 2);
        var second = await client.NextSubscription();
        await Assert.That(rt.HasExited).IsFalse();

        second.TryComplete(new IOException("connection reset"));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rt.WaitForExitAsync().WaitAsync(guard.Token);

        await Assert.That(rt.HasExited).IsTrue();
        await Assert.That(client.SubscriptionCount).IsEqualTo(2);
        await Idle(rt);
    }

    /// <summary>The engine answers a message as soon as it accepts it, however long the turn then runs, so a send
    /// still unanswered after the bound is a wedged engine: the user is told and the agent stays up.</summary>
    [Test]
    public async Task A_send_the_engine_never_answers_fails_that_message_at_its_bound() {
        var time   = new FakeTimeProvider();
        var client = new FakeEngineClient {
            Handler = async (method, _, ct) => {
                if (method == "SendUserCascadeMessage") await Task.Delay(Timeout.Infinite, ct);

                return await FakeEngineClient.Default(method);
            }
        };
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        await client.NextSubscription();

        var written = rt.SendUserInputAndWaitForWriteAsync("go");
        await client.NextCall("SendUserCascadeMessage");
        time.Advance(AntigravityEngineRuntime.SendBound - TimeSpan.FromSeconds(1));
        await Task.Yield();
        await Assert.That(written.IsCompleted).IsFalse();

        await Drive(time, () => written.IsCompleted);

        await Assert.That(written.IsFaulted).IsTrue();
        await Assert.That(rt.HasExited).IsFalse();
        await Idle(rt);
    }

    /// <summary>A send whose answer is lost may still have reached the engine. The engine holding the message as a
    /// step shows it did: the message is the turn, so the next one waits for it and Escape cancels it.</summary>
    [Test]
    [Arguments("""{"status":"CASCADE_RUN_STATUS_RUNNING","trajectory":{"trajectoryId":"traj-1","steps":[{"type":"CORTEX_STEP_TYPE_USER_INPUT","metadata":{"createdAt":"NOW"},"userInput":{"items":[{"text":"first"}]}}]}}""")]
    [Arguments("""{"status":"CASCADE_RUN_STATUS_IDLE","trajectory":{"trajectoryId":"traj-1","steps":[{"type":"CORTEX_STEP_TYPE_USER_INPUT","metadata":{"createdAt":"NOW"},"userInput":{"items":[{"text":"first"}]}}]}}""")]
    public async Task A_lost_send_the_engine_took_stays_the_turn(string trajectory) {
        var time   = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-02T10:00:00Z", CultureInfo.InvariantCulture));
        var lost   = 1;
        var client = new FakeEngineClient {
            Handler = (method, _, _) => method switch {
                "SendUserCascadeMessage" when Interlocked.Decrement(ref lost) >= 0 => Task.FromException<JsonElement>(new IOException("reset")),
                "GetCascadeTrajectory" => Task.FromResult(EngineFrames.Json(trajectory.Replace("NOW", time.GetUtcNow().ToString("o")))),
                _ => FakeEngineClient.Default(method),
            },
        };
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        var stream = await client.NextSubscription();

        await rt.SendUserInputAndWaitForWriteAsync("first");
        var second = rt.SendUserInputAndWaitForWriteAsync("second");
        await rt.SendSpecialKeyAsync("Escape");
        await client.NextCall("CancelCascadeInvocation");
        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(1);

        stream.TryWrite(EngineFrames.Status("RUNNING"));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await second;

        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(2);
    }

    /// <summary>Only the message itself counts: an engine running a run of its own, or holding an earlier input with
    /// the same text, did not take this one, and the user is told it was not delivered.</summary>
    [Test]
    [Arguments("""{"trajectory":{"trajectoryId":"traj-1"}}""")]
    [Arguments("""{"status":"CASCADE_RUN_STATUS_RUNNING","trajectory":{"trajectoryId":"traj-1"}}""")]
    [Arguments("""{"status":"CASCADE_RUN_STATUS_IDLE","trajectory":{"trajectoryId":"traj-1","steps":[{"type":"CORTEX_STEP_TYPE_USER_INPUT","metadata":{"createdAt":"2026-12-02T09:59:00Z"},"userInput":{"items":[{"text":"go"}]}}]}}""")]
    public async Task A_lost_send_the_engine_did_not_take_is_reported_undelivered(string trajectory) {
        var time   = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-02T10:00:00Z", CultureInfo.InvariantCulture));
        var client = new FakeEngineClient {
            Handler = (method, _, _) => method switch {
                "SendUserCascadeMessage" => Task.FromException<JsonElement>(new IOException("reset")),
                "GetCascadeTrajectory"   => Task.FromResult(EngineFrames.Json(trajectory)),
                _                        => FakeEngineClient.Default(method),
            },
        };
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        await client.NextSubscription();

        await Assert.That(async () => await rt.SendUserInputAndWaitForWriteAsync("go")).Throws<IOException>();

        await Assert.That(rt.HasExited).IsFalse();
        await Idle(rt);
    }

    /// <summary>A run the engine starts on its own while a message is being sent is still tracked when that message
    /// never lands: the next message waits for it and Escape cancels it.</summary>
    [Test]
    public async Task A_run_the_engine_started_during_a_send_that_never_landed_stays_the_turn() {
        var lose   = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends  = 0;
        var client = new FakeEngineClient {
            Handler = (method, _, ct) => method == "SendUserCascadeMessage" && Interlocked.Increment(ref sends) == 1
                ? lose.Task.WaitAsync(ct)
                : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();

        var first = rt.SendUserInputAndWaitForWriteAsync("first");
        await client.NextCall("SendUserCascadeMessage");
        await NextOf(rt, AcpEventKind.UserMessage);
        stream.TryWrite(EngineFrames.Status("RUNNING"));
        stream.TryWrite(EngineFrames.Planner(1, "background"));
        await Assert.That((await Next(rt)).Text).IsEqualTo("background");

        lose.TrySetException(new IOException("reset"));
        await Assert.That(async () => await first).Throws<IOException>();

        var second = rt.SendUserInputAndWaitForWriteAsync("second");
        await rt.SendSpecialKeyAsync("Escape");
        await client.NextCall("CancelCascadeInvocation");
        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(1);

        stream.TryWrite(EngineFrames.Status("IDLE"));
        await second;

        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(2);
    }

    /// <summary>A cancel names the cascade, not a run: one still out after its run ended would cancel the next
    /// message's run, so that message waits for it.</summary>
    [Test]
    public async Task A_message_waits_for_a_cancel_still_out_after_its_run_ended() {
        var cancel = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeEngineClient {
            Handler = (method, _, ct) => method == "CancelCascadeInvocation" ? cancel.Task.WaitAsync(ct) : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);

        try {
            var stream = await client.NextSubscription();
            stream.TryWrite(EngineFrames.Status("RUNNING"));
            stream.TryWrite(EngineFrames.Planner(1, "background"));
            await NextOf(rt, AcpEventKind.AssistantText);

            var escape = rt.SendSpecialKeyAsync("Escape");
            await client.NextCall("CancelCascadeInvocation");
            stream.TryWrite(EngineFrames.Status("IDLE"));
            stream.TryWrite(EngineFrames.Planner(2, "settled", status: "IDLE"));
            await NextOf(rt, AcpEventKind.AssistantText);

            var next = rt.SendUserInputAndWaitForWriteAsync("next");
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            await Assert.That(next.IsCompleted).IsFalse();
            await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(0);

            cancel.TrySetResult(EngineFrames.Json("{}"));
            await escape.WaitAsync(TimeSpan.FromSeconds(10));
            await next.WaitAsync(TimeSpan.FromSeconds(10));

            await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(1);
        } finally {
            cancel.TrySetResult(EngineFrames.Json("{}"));
        }
    }

    /// <summary>When the engine answers neither the send nor the status read, whether the message reached it cannot
    /// be known, and the agent stops rather than run a second message beside it.</summary>
    [Test]
    public async Task A_lost_send_on_an_engine_that_stopped_answering_fails_the_agent() {
        var client = new FakeEngineClient {
            Handler = (method, _, _) => method is "SendUserCascadeMessage" or "GetCascadeTrajectory"
                ? Task.FromException<JsonElement>(new IOException("reset"))
                : FakeEngineClient.Default(method),
        };
        await using var rt = Runtime(new FakeEngineProcess(), client);
        await client.NextSubscription();

        var written = rt.SendUserInputAndWaitForWriteAsync("go");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rt.WaitForExitAsync().WaitAsync(guard.Token);

        await Assert.That(written.IsFaulted).IsTrue();
        await Assert.That(rt.HasExited).IsTrue();
    }

    /// <summary>Only a stream that delivered nothing since the last drop spends the budget, so an idle agent
    /// whose stream closes now and then stays up with no turn to refill it.</summary>
    [Test]
    public async Task An_idle_agent_survives_drops_separated_by_a_frame() {
        var time   = new FakeTimeProvider();
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        var first = await client.NextSubscription();
        await Next(rt);

        first.TryComplete();
        await Drive(time, () => client.SubscriptionCount == 2);
        var second = await client.NextSubscription();
        second.TryWrite(EngineFrames.Planner(1, "still here", status: "IDLE"));
        await Assert.That((await Next(rt)).Text).IsEqualTo("still here");

        second.TryComplete(new IOException("connection reset"));
        await Drive(time, () => client.SubscriptionCount == 3);

        await Assert.That(rt.HasExited).IsFalse();
        await Assert.That(client.SubscriptionCount).IsEqualTo(3);
    }

    /// <summary>An engine that closes every stream right after its snapshot is resubscribed on a doubling delay, not
    /// in a loop, and a stream that stayed open long enough starts the delay over.</summary>
    [Test]
    public async Task Resubscribes_back_off_while_streams_close_after_one_frame() {
        var time   = new TimerCountingTimeProvider();
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        var stream = await client.NextSubscription();
        await Next(rt);

        async Task CloseAfterAFrame(TimeSpan expectedDelay) {
            var subscriptions = client.SubscriptionCount;
            var timers        = time.Timers;

            stream.TryWrite(EngineFrames.Planner((uint)subscriptions, "snapshot", status: "IDLE"));
            await Next(rt);
            stream.TryComplete();
            await time.WaitForTimers(timers + 1);

            time.Advance(expectedDelay - TimeSpan.FromMilliseconds(1));
            await Task.Delay(50);
            await Assert.That(client.SubscriptionCount).IsEqualTo(subscriptions);

            time.Advance(TimeSpan.FromMilliseconds(1));
            stream = await client.NextSubscription();
        }

        await CloseAfterAFrame(TimeSpan.FromSeconds(1));
        await CloseAfterAFrame(TimeSpan.FromSeconds(2));
        await CloseAfterAFrame(TimeSpan.FromSeconds(4));

        time.Advance(TimeSpan.FromSeconds(61));
        await CloseAfterAFrame(TimeSpan.FromSeconds(1));

        await Assert.That(rt.HasExited).IsFalse();
    }

    /// <summary>Owner cancellation ends the delay at once: fake time never reaches it, so a delay that ignored
    /// cancellation would hold disposal until the guard.</summary>
    [Test]
    public async Task Terminating_during_the_resubscribe_delay_ends_without_another_subscription() {
        var time   = new TimerCountingTimeProvider();
        var client = new FakeEngineClient();
        var rt     = Runtime(new FakeEngineProcess(), client, time: time);
        var stream = await client.NextSubscription();
        await Next(rt);
        var timers = time.Timers;

        stream.TryComplete();
        await time.WaitForTimers(timers + 1);

        await rt.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(client.SubscriptionCount).IsEqualTo(1);
    }

    [Test]
    public async Task Two_drops_with_no_frame_between_go_terminal() {
        var time   = new FakeTimeProvider();
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client, time: time);
        var first = await client.NextSubscription();

        first.TryComplete();
        await Drive(time, () => client.SubscriptionCount == 2);
        var second = await client.NextSubscription();
        second.TryComplete();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rt.WaitForExitAsync().WaitAsync(guard.Token);

        await Assert.That(rt.ExitCode).IsEqualTo(1);
        await Assert.That(client.SubscriptionCount).IsEqualTo(2);
    }

    /// <summary>A frame the runtime cannot handle is skipped, not taken for a dropped stream.</summary>
    [Test]
    public async Task A_frame_that_fails_to_handle_does_not_drop_the_stream() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await Next(rt);

        stream.TryWrite(EngineFrames.Json("5"));
        stream.TryWrite(EngineFrames.Json("[]"));
        stream.TryWrite(EngineFrames.Planner(1, "after", status: "IDLE"));

        await Assert.That((await Next(rt)).Text).IsEqualTo("after");
        await Assert.That(client.SubscriptionCount).IsEqualTo(1);
        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task A_malformed_step_mid_turn_does_not_end_the_agent() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("go");

        for (var i = 0; i < 3; i++) {
            stream.TryWrite(EngineFrames.Json(
                """{"update":{"status":"CASCADE_RUN_STATUS_RUNNING","mainTrajectoryUpdate":{"stepsUpdate":{"indices":[1],"steps":[{"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","status":"CORTEX_STEP_STATUS_DONE","plannerResponse":"x"}]}}}}"""));
        }

        stream.TryWrite(EngineFrames.Planner(2, "done"));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await Idle(rt);

        await Assert.That(rt.HasExited).IsFalse();
        await Assert.That(client.SubscriptionCount).IsEqualTo(1);
    }

    [Test]
    public async Task Stream_end_after_the_process_exited_marks_the_runtime_exited() {
        var proc   = new FakeEngineProcess();
        var client = new FakeEngineClient();
        await using var rt = Runtime(proc, client);
        var stream = await client.NextSubscription();

        proc.HasExited = true;
        proc.ExitCode  = 3;
        stream.TryComplete();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await rt.WaitForExitAsync().WaitAsync(guard.Token);

        await Assert.That(client.SubscriptionCount).IsEqualTo(1);
        await Assert.That(rt.ExitCode).IsEqualTo(3);
    }

    [Test]
    public async Task Raw_input_is_not_supported() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);

        await Assert.ThrowsAsync<NotSupportedException>(() => rt.SendRawInputAsync([1]));
        await Assert.That((rt.Vendor, rt.EmitsTerminalOutput, rt.Pid, rt.AcpSessionId)).IsEqualTo(("antigravity", false, 4242, "cascade-1"));
    }

    /// <summary>A RUNNING with no turn open is the engine re-invoking the model after a background command finished:
    /// it must read as working, then as waiting once IDLE arrives. The user turn first makes the agent wait, so the
    /// self-started run has a wait to clear.</summary>
    [Test]
    public async Task A_run_the_engine_starts_itself_is_a_turn_until_idle() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var clock  = new AgentActivityClock(new FakeTimeProvider());
        rt.ActivityClock = clock;
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("build in the background");
        stream.TryWrite(EngineFrames.CommandCall(1, "bg-1"));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await Idle(rt);
        await WaitHarness.PollUntilAsync(() => clock.AwaitingInput);

        stream.TryWrite(EngineFrames.CommandResult(2, "bg-1", "DONE", "built"));
        await WaitHarness.PollUntilAsync(() => clock.TurnInFlight);
        await Assert.That(clock.AwaitingInput).IsFalse();

        stream.TryWrite(EngineFrames.Planner(3, "The build finished."));
        stream.TryWrite(EngineFrames.Status("IDLE"));
        await WaitHarness.PollUntilAsync(() => !clock.TurnInFlight);
        await Assert.That(clock.AwaitingInput).IsTrue();
        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task Escape_during_a_run_the_engine_started_itself_cancels_it() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var clock  = new AgentActivityClock(new FakeTimeProvider());
        rt.ActivityClock = clock;
        var stream = await client.NextSubscription();

        stream.TryWrite(EngineFrames.CommandCall(1, "call-1"));
        await Assert.That((await NextOf(rt, AcpEventKind.ToolCall)).ToolCallId).IsEqualTo("call-1");
        await WaitHarness.PollUntilAsync(() => clock.TurnInFlight);

        await rt.SendSpecialKeyAsync("Escape");

        var cancel = await client.NextCall("CancelCascadeInvocation");
        await Assert.That(cancel.GetProperty("cascadeId").GetString()).IsEqualTo("cascade-1");

        stream.TryWrite(EngineFrames.Status("IDLE"));
        var settled = await NextOf(rt, AcpEventKind.ToolResult);
        await Assert.That((settled.ToolCallId, settled.ToolIsError)).IsEqualTo(("call-1", true));
        await WaitHarness.PollUntilAsync(() => clock.AwaitingInput);
        await Assert.That(clock.TurnInFlight).IsFalse();
        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task Input_sent_during_a_run_the_engine_started_itself_waits_for_it() {
        var client = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var clock  = new AgentActivityClock(new FakeTimeProvider());
        rt.ActivityClock = clock;
        var stream = await client.NextSubscription();
        stream.TryWrite(EngineFrames.Status("RUNNING"));
        await WaitHarness.PollUntilAsync(() => clock.TurnInFlight);

        var written = rt.SendUserInputAndWaitForWriteAsync("next");
        var idle    = rt.WaitForTurnIdleAsync(CancellationToken.None);
        await Task.Delay(200);
        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(0);
        await Assert.That(written.IsCompleted).IsFalse();
        await Assert.That(idle.IsCompleted).IsFalse();

        stream.TryWrite(EngineFrames.Status("IDLE"));
        await written.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(client.CallCount("SendUserCascadeMessage")).IsEqualTo(1);
        await Assert.That(clock.TurnInFlight).IsTrue();
    }

    /// <summary>A client whose first cancel is held until the returned source is completed.</summary>
    static (FakeEngineClient Client, TaskCompletionSource<JsonElement> Release) HeldCancelClient() {
        var release = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancels = 0;
        var client  = new FakeEngineClient {
            Handler = (method, _, _) => method == "CancelCascadeInvocation" && Interlocked.Increment(ref cancels) == 1
                ? release.Task
                : FakeEngineClient.Default(method),
        };

        return (client, release);
    }

    /// <summary>An interrupted user turn's worker stamps its end only once its cancel returns; by then the engine may
    /// have started a run of its own, which that late stamp must not end.</summary>
    [Test]
    public async Task A_user_turn_ending_after_its_cancel_returns_leaves_a_later_self_started_run_in_flight() {
        var (client, release) = HeldCancelClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var clock  = new AgentActivityClock(new FakeTimeProvider());
        rt.ActivityClock = clock;
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("first");
        stream.TryWrite(EngineFrames.Status("RUNNING"));

        var escape = rt.SendSpecialKeyAsync("Escape");
        await client.NextCall("CancelCascadeInvocation");
        stream.TryWrite(EngineFrames.Status("IDLE"));
        stream.TryWrite(EngineFrames.Planner(2, "Picking the build back up."));
        stream.TryWrite(EngineFrames.Planner(3, "Still going."));
        // Frames are handled in order, so the second one's text proves the first opened the run.
        await Assert.That((await NextOf(rt, AcpEventKind.AssistantText)).Text).IsEqualTo("Picking the build back up.");
        await Assert.That((await NextOf(rt, AcpEventKind.AssistantText)).Text).IsEqualTo("Still going.");

        release.TrySetResult(EngineFrames.Json("{}"));
        await escape;
        await Task.Delay(200);

        await Assert.That(clock.TurnInFlight).IsTrue();
        await Assert.That(clock.AwaitingInput).IsFalse();

        stream.TryWrite(EngineFrames.Status("IDLE"));
        await WaitHarness.PollUntilAsync(() => clock.AwaitingInput);
        await Assert.That(clock.TurnInFlight).IsFalse();
    }

    /// <summary>The cancel names the cascade, so one still out when the engine starts a run of its own ends that run
    /// too, and the run's open calls settle as interrupted.</summary>
    [Test]
    public async Task A_self_started_run_opened_while_a_cancel_is_out_settles_as_interrupted_when_it_lands() {
        var (client, release) = HeldCancelClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var stream = await client.NextSubscription();
        await rt.SendUserInputAndWaitForWriteAsync("first");
        stream.TryWrite(EngineFrames.Status("RUNNING"));

        var escape = rt.SendSpecialKeyAsync("Escape");
        await client.NextCall("CancelCascadeInvocation");
        stream.TryWrite(EngineFrames.Status("IDLE"));
        stream.TryWrite(EngineFrames.CommandCall(2, "s-call"));
        stream.TryWrite(EngineFrames.Planner(3, "Running it."));
        await Assert.That((await NextOf(rt, AcpEventKind.ToolCall)).ToolCallId).IsEqualTo("s-call");
        await NextOf(rt, AcpEventKind.AssistantText);

        release.TrySetResult(EngineFrames.Json("{}"));
        await escape;
        stream.TryWrite(EngineFrames.Status("IDLE"));

        var settled = await NextOf(rt, AcpEventKind.ToolResult);
        await Assert.That((settled.ToolCallId, settled.ToolResult, settled.ToolIsError))
            .IsEqualTo(("s-call", "[Request interrupted by user for tool use]", true));
        await Assert.That(rt.HasExited).IsFalse();
    }

    /// <summary>Captured live: the engine moves a command to the background, the turn ends, the command's result
    /// arrives while no turn is open, and the engine then starts a run of its own to report it.</summary>
    [Test]
    public async Task A_background_result_landing_between_turns_reaches_the_transcript() {
        var updates = EngineFixtures.Updates("stream-background-result.jsonl").ToList();
        var client  = new FakeEngineClient();
        await using var rt = Runtime(new FakeEngineProcess(), client);
        var clock   = new AgentActivityClock(new FakeTimeProvider());
        rt.ActivityClock = clock;
        var stream  = await client.NextSubscription();
        stream.TryWrite(EngineFixtures.Frame(updates[0]));
        await rt.SendUserInputAndWaitForWriteAsync("Run the shell command sleep 20; echo BG-TWO and then tell me exactly what it printed.");

        foreach (var update in updates.Skip(1)) stream.TryWrite(EngineFixtures.Frame(update));

        var seen = new List<AcpEventEnvelope>();
        while (seen.LastOrDefault() is not { Kind: AcpEventKind.AssistantText, Text: { } text } || !text.StartsWith("The command printed"))
            seen.Add(await Next(rt));

        var result = seen.Single(e => e.Kind == AcpEventKind.ToolResult);
        await Assert.That((result.ToolCallId, result.ToolIsError)).IsEqualTo(("call_17878395535379817686", false));
        await Assert.That(result.ToolResult).Contains("BG-TWO");
        await WaitHarness.PollUntilAsync(() => clock.AwaitingInput);
        await Assert.That(clock.TurnInFlight).IsFalse();
    }
}
