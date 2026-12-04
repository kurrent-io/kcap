using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Policy;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>
/// Drives the real <see cref="CodexAppServerHostedAgentRuntime"/> lifecycle against
/// <see cref="FakeCodexAppServer"/> over in-memory pipes — no child process. Covers the handshake +
/// hook-trust preflight (proceed / seed-and-restart / missing), a round settling from
/// <c>turn/completed</c>, the always-decline approval bridge, usage capture, backpressure retry, and
/// transport-death unblocking a pending round.
/// </summary>
public class CodexAppServerHostedAgentRuntimeTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    sealed class FakeProcess : IAcpProcess {
        public int  Pid       => 4242;
        public bool HasExited { get; private set; }
        public int? ExitCode  => HasExited ? 0 : null;
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public Task TerminateAsync(TimeSpan? timeout = null) { HasExited = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { HasExited = true; return ValueTask.CompletedTask; }
    }

    static CodexAppServerLaunch Launch(string? model = null, string? prompt = null, string sandbox = "read-only",
            string? effort = null, string approval = "never", string? resumeSessionId = null, string? cutTurnId = null,
            string? guestProfile = null) =>
        new(Cwd: "/tmp/wt", Model: model, Effort: effort, InitialPrompt: prompt, Sandbox: sandbox,
            Approval: approval, WritableRoots: ["/tmp/wt"], ClientVersion: "0.146.0",
            ResumeSessionId: resumeSessionId, CutTurnId: cutTurnId, GuestProfile: guestProfile);

    /// <summary>A resumed thread restores the permissions it last ran under unless the request names others, so a guest's
    /// start and resume both name its profile and send no legacy sandbox, which would replace it.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("thread-parked-1")]
    public async Task A_guests_thread_start_and_resume_name_its_profile(string? resumeSessionId) {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: resumeSessionId, guestProfile: "kcap-guest-0a1b"));

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync();

        await Assert.That(fake.LastThreadProfile).IsEqualTo("kcap-guest-0a1b");
        await Assert.That(resumeSessionId is null ? fake.LastThreadStartSandbox : fake.LastResumeSandbox).IsNull();
    }

    /// <summary>Builds a spawn delegate that hands each spawn a fresh fake (indexed), recording the
    /// seed passed on each call so the restart path is assertable.</summary>
    static (CodexAppServerHostedAgentRuntime Runtime, List<string?> Seeds, Func<int, FakeCodexAppServer> Fake)
            Build(Func<int, FakeCodexAppServer> fakeFor, CodexAppServerLaunch launch,
                  bool emitEnvelopes = false, bool deferFirstTurn = false,
                  Func<AcpInteractionRequest, CancellationToken, Task<AcpInteractionDecision>>? requestInteraction = null,
                  CodexHostedPolicySeam? policy = null, TimeProvider? time = null) {
        var seeds  = new List<string?>();
        var fakes  = new List<FakeCodexAppServer>();
        var index  = 0;

        CodexAppServerSpawn spawn = (seed, _) => {
            seeds.Add(seed);
            var fake = fakeFor(index++);
            fakes.Add(fake);
            var conn = fake.ConnectClient();
            return Task.FromResult<(CodexAppServerConnection, IAcpProcess)>((conn, new FakeProcess()));
        };

        var runtime = new CodexAppServerHostedAgentRuntime(
            spawn, launch, clock: null, NullLogger.Instance,
            emitEnvelopeTranscript: emitEnvelopes, deferFirstTurn: deferFirstTurn,
            agentId: requestInteraction is null ? null : "agent-1",
            requestInteraction: requestInteraction is null ? null : (request, ct, _) => requestInteraction(request, ct),
            approvalTimeout: TimeSpan.FromSeconds(5), timeProvider: time ?? TimeProvider.System, policy: policy);
        return (runtime, seeds, i => fakes[i]);
    }

    static List<AcpEventEnvelope> DrainAvailable(CodexAppServerHostedAgentRuntime runtime) {
        var list = new List<AcpEventEnvelope>();
        while (runtime.Envelopes.TryRead(out var e)) list.Add(e);
        return list;
    }

    [Test]
    public async Task Handshake_starts_thread_reports_model_and_opts_out_of_deltas() {
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex" };
        var (runtime, _, _) = Build(_ => fake, Launch());

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(runtime.ThreadId).IsEqualTo("thread-abc");
        await Assert.That(runtime.ResolvedModel).IsEqualTo("gpt-5.3-codex");
        await Assert.That(fake.ReceivedMethods).Contains("initialize");
        await Assert.That(fake.ReceivedMethods).Contains("hooks/list");
        await Assert.That(fake.ReceivedMethods).Contains("thread/start");
        await Assert.That(fake.InitializeOptOuts).Contains("item/agentMessage/delta");
        await Assert.That(fake.LastThreadStartSandbox).IsEqualTo("read-only");

        await runtime.DisposeAsync();
    }

    /// <summary>The "default" no-override sentinel is omitted from both thread/start and turn/start,
    /// so Codex resolves the model from ~/.codex/config.toml; sending <c>model:"default"</c> to a
    /// ChatGPT-auth account is a 400.</summary>
    [Test]
    public async Task Default_model_sentinel_is_omitted_from_thread_start_and_turn_start() {
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex" };
        var (runtime, _, _) = Build(_ => fake, Launch(model: "default"));

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("go").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.LastThreadStartHadModel).IsFalse();
        await Assert.That(fake.LastTurnStartHadModel).IsFalse();
        await Assert.That(runtime.ResolvedModel).IsEqualTo("gpt-5.3-codex");

        await runtime.DisposeAsync();
    }

    /// <summary>A concrete model is passed through verbatim on both thread/start and turn/start
    /// (the sentinel handling strips only "default", never a real override).</summary>
    [Test]
    public async Task Concrete_model_is_passed_on_thread_start_and_turn_start() {
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex" };
        var (runtime, _, _) = Build(_ => fake, Launch(model: "gpt-5.3-codex"));

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("go").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.LastThreadStartModel).IsEqualTo("gpt-5.3-codex");
        await Assert.That(fake.LastTurnStartModel).IsEqualTo("gpt-5.3-codex");

        await runtime.DisposeAsync();
    }

    /// <summary>Usage is attributed to the resolved model, so an empty one from thread/start would leave it unpriceable.</summary>
    [Test]
    [Arguments("gpt-5.3-codex", "gpt-5.3-codex")]
    [Arguments("default",       null)]
    public async Task An_empty_thread_model_falls_back_to_the_launch_model(string launchModel, string? resolved) {
        var fake = new FakeCodexAppServer { Model = "" };
        var (runtime, _, _) = Build(_ => fake, Launch(model: launchModel));

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(runtime.ResolvedModel).IsEqualTo(resolved);

        await runtime.DisposeAsync();
    }

    /// <summary>A reroute away from the resolved model must not leave later usage attributed to it,
    /// even when the new model's id is blank.</summary>
    [Test]
    [Arguments("gpt-5.4-codex", "gpt-5.4-codex")]
    [Arguments("",              null)]
    public async Task Reroute_notification_updates_the_resolved_model_from_toModel(string toModel, string? resolved) {
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex", RerouteToModelOnTurn = toModel };
        var (runtime, _, _) = Build(_ => fake, Launch());

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("go").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(runtime.ResolvedModel).IsEqualTo(resolved);

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Envelope_transcript_emits_a_token_usage_delta_through_the_forward_buffer() {
        // Gate ON: the real HandleNotification path feeds the mapper + forward buffer, so a turn's usage
        // notification surfaces as a token_usage envelope on IAcpTranscriptSource.Envelopes.
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex", EmitUsageOnTurn = (input: 120, output: 40, total: 160) };
        var (runtime, _, _) = Build(_ => fake, Launch(), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        // With the transcript on, the mapper needs the delta streams, so initialize must opt out of none
        // (otherwise the app-server would never send the ephemeral notifications the gate is meant to enable).
        await Assert.That(fake.InitializeOptOuts).IsEmpty();

        await runtime.SendUserInputAsync("go").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        // The read loop processes usage BEFORE turn/completed (which unblocked the wait), so it is buffered.
        var usage = DrainAvailable(runtime).Single(e => e.Kind == AcpEventKind.TokenUsage);
        await Assert.That(usage.UsageInputTokens).IsEqualTo(120L);
        await Assert.That(usage.UsageOutputTokens).IsEqualTo(40L);
        await Assert.That(usage.Model).IsEqualTo("gpt-5.3-codex");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Envelope_transcript_is_dormant_when_the_gate_is_off() {
        // Default (reviewer path): the notification pump never feeds the buffer, so Envelopes stays empty
        // even after a turn with usage — the shipped reviewer control-plane behavior is byte-unchanged.
        var fake = new FakeCodexAppServer { EmitUsageOnTurn = (input: 120, output: 40, total: 160) };
        var (runtime, _, _) = Build(_ => fake, Launch()); // emitEnvelopes defaults false
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("go").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(DrainAvailable(runtime)).IsEmpty();

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Deferred_first_turn_holds_the_initial_prompt_until_BeginFirstTurn() {
        // The load-bearing ordering: with deferral on, StartAsync must establish the thread but leave NO
        // turn/start behind (a hook could otherwise fire before the source claim commits).
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(prompt: "review this"), deferFirstTurn: true);

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(runtime.RequiresSourceClaimBeforeFirstTurn).IsTrue();
        await Assert.That(runtime.ThreadId).IsEqualTo("thread-abc");
        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/start");

        await runtime.BeginFirstTurnAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).Contains("turn/start");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Cancelled_BeginFirstTurn_does_not_dispatch_the_held_turn() {
        // A launch cancelled during the source claim must not release the held first turn — BeginFirstTurn
        // observes the token BEFORE unsealing, so turn/start never leaves for a finalizing agent.
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(prompt: "review this"), deferFirstTurn: true);

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/start");

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(async () => await runtime.BeginFirstTurnAsync(cts.Token)).Throws<OperationCanceledException>();
        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/start"); // never unsealed ⇒ never dispatched

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Single_phase_launch_dispatches_the_initial_prompt_at_start() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(prompt: "review this")); // deferFirstTurn defaults false

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(runtime.RequiresSourceClaimBeforeFirstTurn).IsFalse();
        await Assert.That(fake.ReceivedMethods).Contains("turn/start"); // no deferral ⇒ the prompt drives the first turn at start

        await runtime.DisposeAsync();
    }

    // ── Resume routing (thread/resume vs thread/start) ────────────────────────────────────────────

    [Test]
    public async Task Resume_launch_issues_thread_resume_carrying_the_thread_id() {
        // A parked reviewer relaunch (ResumeSessionId set) must REOPEN the existing thread via
        // thread/resume — carrying its threadId — never thread/start (which would fork the transcript).
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex" };
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: "thread-parked-1"));

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).Contains("thread/resume");
        await Assert.That(fake.ReceivedMethods).DoesNotContain("thread/start");
        await Assert.That(fake.LastResumeThreadId).IsEqualTo("thread-parked-1");
        // response.thread.id echoes the requested id, so the runtime keeps the resumed thread's canonical id.
        await Assert.That(runtime.ThreadId).IsEqualTo("thread-parked-1");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Fresh_launch_issues_thread_start_not_resume() {
        // The discriminating companion: with no ResumeSessionId the runtime mints a fresh thread —
        // thread/start, never thread/resume, and no threadId carried.
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch());

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).Contains("thread/start");
        await Assert.That(fake.ReceivedMethods).DoesNotContain("thread/resume");
        await Assert.That(fake.LastResumeThreadId).IsNull();

        await runtime.DisposeAsync();
    }

    /// A thread this runtime started has every refusal in it pass through here; a resumed one may not, so its
    /// judge can never allow.
    [Test]
    [Arguments(null, "thread-abc", true)]
    [Arguments("thread-parked-1", "thread-parked-1", false)]
    public async Task Only_a_started_thread_is_bridged_since_start(string? resumeSessionId, string threadId, bool complete) {
        var refusals = new PermissionRefusalLedger();
        var snapshot = new PolicySnapshot("snap-1", [], false, []);
        var policy   = new CodexHostedPolicySeam(snapshot, null, _ => { }, refusals, () => null, "agent-1", TimeProvider.System, NullLogger.Instance);
        var (runtime, _, _) = Build(_ => new FakeCodexAppServer(), Launch(resumeSessionId: resumeSessionId), policy: policy);

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(refusals.Declare(threadId).Complete).IsEqualTo(complete);
        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Resume_with_blank_id_fails_the_launch_and_never_forks() {
        // A present-but-BLANK ResumeSessionId is resume INTENT with an invalid id — it must
        // fail the launch, NOT silently fall back to thread/start (which would fork the transcript). Guards
        // a bad persisted/wire value against the no-silent-fork invariant.
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: ""));

        await Assert.That(async () => await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard))
            .Throws<InvalidOperationException>();

        // Neither thread verb was issued — the launch failed before forking.
        await Assert.That(fake.ReceivedMethods).DoesNotContain("thread/start");
        await Assert.That(fake.ReceivedMethods).DoesNotContain("thread/resume");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Resume_baselines_first_usage_then_emits_a_correct_incremental_delta() {
        // On resume the runtime calls UsageBaselineOnNextNotification: the first post-resume usage snapshot
        // (thread-CUMULATIVE, round 1 included) is consumed as the baseline and emits NO token_usage; the
        // next snapshot yields the incremental delta. Without that baseline the first snapshot
        // would emit the whole cumulative total as a delta — a double-count of round 1.
        var fake = new FakeCodexAppServer { Model = "gpt-5.3-codex", EmitUsageOnTurn = (input: 120, output: 40, total: 160) };
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: "thread-parked-1"), emitEnvelopes: true);

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await Assert.That(fake.ReceivedMethods).Contains("thread/resume");

        // Round-2 turn 1: the cumulative usage (120/40) is the baseline — NO token_usage envelope emitted.
        await runtime.SendUserInputAsync("round 2 turn 1").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        await Assert.That(DrainAvailable(runtime).Any(e => e.Kind == AcpEventKind.TokenUsage)).IsFalse();

        // Round-2 turn 2: a HIGHER cumulative (200/70) yields the incremental delta 80/30, NOT the raw 200/70.
        fake.EmitUsageOnTurn = (input: 200, output: 70, total: 270);
        await runtime.SendUserInputAsync("round 2 turn 2").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        var usage = DrainAvailable(runtime).Single(e => e.Kind == AcpEventKind.TokenUsage);
        await Assert.That(usage.UsageInputTokens).IsEqualTo(80L);
        await Assert.That(usage.UsageOutputTokens).IsEqualTo(30L);

        await runtime.DisposeAsync();
    }

    /// The app-server restates a resumed thread's cumulative usage while answering thread/resume. That restatement
    /// is the baseline, not new usage: emitting it would bill the whole thread again on every resume.
    [Test]
    public async Task Usage_restated_while_resuming_is_the_baseline_not_a_delta() {
        var fake = new FakeCodexAppServer {
            Model = "gpt-5.3-codex", EmitUsageOnResume = (input: 120, output: 40, total: 160), EmitUsageOnTurn = (input: 200, output: 70, total: 270),
        };
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: "thread-parked-1"), emitEnvelopes: true);

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("next turn").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        var usage = DrainAvailable(runtime).Where(e => e.Kind == AcpEventKind.TokenUsage).ToList();
        await Assert.That(usage).Count().IsEqualTo(1);
        await Assert.That(usage[0].UsageInputTokens).IsEqualTo(80L);
        await Assert.That(usage[0].UsageOutputTokens).IsEqualTo(30L);

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Round_settles_from_turn_completed_and_pins_never_approval() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("please review").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).Contains("turn/start");
        await Assert.That(fake.LastTurnApprovalPolicy).IsEqualTo("never");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Compaction_is_sent_for_the_thread_once_the_active_turn_ends() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);
        var start = runtime.StartCompaction(Guid.NewGuid());

        await Assert.That(start.Kind).IsEqualTo(CompactionStartKind.Started);
        await Assert.That(fake.ReceivedMethods).DoesNotContain("thread/compact/start");

        await fake.CompleteHeldTurnAsync();
        await start.Written!.WaitAsync(HangGuard);
        await start.Finished!.WaitAsync(HangGuard);

        await Assert.That(fake.LastCompactThreadId).IsEqualTo(fake.ThreadId);
        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/steer");

        await runtime.DisposeAsync();
    }

    /// <summary>The app server records no message for a compaction, so the runtime records the request as its turn
    /// starts, stamped with its dispatch, for the server to retire that dispatch by.</summary>
    [Test]
    public async Task An_accepted_compaction_is_recorded_as_its_dispatchs_message() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        var dispatch = Guid.NewGuid();

        var start = runtime.StartCompaction(dispatch);
        await start.Written!.WaitAsync(HangGuard);
        await start.Finished!.WaitAsync(HangGuard);

        AcpEventEnvelope? recorded = null;
        var deadline = DateTime.UtcNow + HangGuard;
        while (recorded is null && DateTime.UtcNow < deadline) {
            recorded = DrainAvailable(runtime).FirstOrDefault(e => e.Kind == AcpEventKind.UserMessage && e.DispatchId == dispatch);
            if (recorded is null) await Task.Delay(10);
        }

        await Assert.That(recorded?.Text).IsEqualTo("/compact");

        await runtime.DisposeAsync();
    }

    /// <summary>A compaction Codex runs on its own inside the active turn is not the one asked for, which is recorded only
    /// once its own turn starts.</summary>
    [Test]
    public async Task An_automatic_compaction_ahead_of_a_requested_one_is_not_recorded_as_it() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true };
        var (runtime, _, _) = Build(_ => fake, Launch(), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);
        var dispatch = Guid.NewGuid();

        var start = runtime.StartCompaction(dispatch);
        await fake.SendNotificationAsync("item/started", new JsonObject {
            ["threadId"] = fake.ThreadId, ["turnId"] = "turn-1",
            ["item"]     = new JsonObject { ["type"] = "contextCompaction", ["id"] = "auto-1" },
        });
        // Usage notified after the automatic item marks the read loop as past it.
        await fake.SendNotificationAsync("thread/tokenUsage/updated", new JsonObject {
            ["threadId"] = fake.ThreadId, ["turnId"] = "turn-1",
            ["tokenUsage"] = new JsonObject {
                ["total"] = new JsonObject { ["inputTokens"] = 1, ["cachedInputTokens"] = 0, ["outputTokens"] = 1, ["reasoningOutputTokens"] = 0, ["totalTokens"] = 2 },
                ["last"]  = new JsonObject { ["inputTokens"] = 1, ["cachedInputTokens"] = 0, ["outputTokens"] = 1, ["reasoningOutputTokens"] = 0, ["totalTokens"] = 2 },
            },
        });
        var beforeTurn = new List<AcpEventEnvelope>();
        var past = DateTime.UtcNow + HangGuard;
        while (!beforeTurn.Any(e => e.Kind == AcpEventKind.TokenUsage) && DateTime.UtcNow < past) {
            beforeTurn.AddRange(DrainAvailable(runtime));
            await Task.Delay(10);
        }
        await Assert.That(beforeTurn.Any(e => e.Kind == AcpEventKind.TokenUsage)).IsTrue();
        await Assert.That(beforeTurn.Any(e => e.DispatchId == dispatch)).IsFalse();

        await fake.CompleteHeldTurnAsync();
        await start.Finished!.WaitAsync(HangGuard);

        var recorded = new List<AcpEventEnvelope>();
        var deadline = DateTime.UtcNow + HangGuard;
        while (recorded.Count == 0 && DateTime.UtcNow < deadline) {
            recorded.AddRange(DrainAvailable(runtime).Where(e => e.Kind == AcpEventKind.UserMessage && e.DispatchId == dispatch));
            if (recorded.Count == 0) await Task.Delay(10);
        }

        await Assert.That(recorded.Select(e => e.Text ?? "")).IsEquivalentTo(["/compact"]);
        await Assert.That(fake.ReceivedMethods).Contains("thread/compact/start");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Input_on_an_active_turn_is_steered_not_restarted() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);  // turn/start — turn stays active
        await runtime.SendUserInputAsync("second").WaitAsync(HangGuard); // steered onto the active turn

        await Assert.That(fake.ReceivedMethods).Contains("turn/steer");
        await Assert.That(fake.LastSteerExpectedTurnId).IsEqualTo("turn-1");
        await Assert.That(fake.LastSteerText).IsEqualTo("second");
        await Assert.That(fake.ReceivedMethods.Count(m => m == "turn/start")).IsEqualTo(1); // NOT restarted

        await fake.CompleteHeldTurnAsync();
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync();
    }

    /// <summary>Escape is the hosted UI's interrupt: it must stop the running turn, and the turn Codex then ends as
    /// interrupted must leave the agent idle, taking the next input as a new turn.</summary>
    [Test]
    public async Task Escape_interrupts_the_active_turn_and_the_next_input_starts_a_new_one() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);

        await runtime.SendSpecialKeyAsync(SpecialKeys.Escape).WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.LastInterruptThreadId).IsEqualTo("thread-abc");
        await Assert.That(fake.LastInterruptTurnId).IsEqualTo("turn-1");

        fake.HoldTurnOpen = false;
        await runtime.SendUserInputAsync("second").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods.Count(m => m == "turn/start")).IsEqualTo(2);
        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/steer");
        await runtime.DisposeAsync();
    }

    /// <summary>Only Escape on a running turn interrupts; the input sent afterwards is the barrier, since the
    /// connection writes frames in order.</summary>
    [Test]
    [Arguments(SpecialKeys.Escape, false)]
    [Arguments(SpecialKeys.Tab, true)]
    [Arguments(SpecialKeys.CtrlC, true)]
    public async Task A_key_that_is_not_an_interrupt_sends_nothing(string key, bool turnActive) {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        if (turnActive) await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);

        await runtime.SendSpecialKeyAsync(key).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("barrier").WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/interrupt");
        await fake.CompleteHeldTurnAsync();
        await runtime.DisposeAsync();
    }

    /// <summary>A hung model request can leave turn/interrupt unanswered, and the hub delivers keys one at a time:
    /// Escape must return once the interrupt is sent, never throw, and leave the turn to end as Codex reports it.</summary>
    [Test]
    [Arguments(InterruptReply.Unanswered)]
    [Arguments(InterruptReply.Error)]
    public async Task An_interrupt_that_fails_or_goes_unanswered_neither_blocks_nor_throws(InterruptReply reply) {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true, OnInterrupt = reply };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);

        await runtime.SendSpecialKeyAsync(SpecialKeys.Escape).WaitAsync(HangGuard);

        await fake.CompleteHeldTurnAsync("interrupted");
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        fake.HoldTurnOpen = false;
        await runtime.SendUserInputAsync("second").WaitAsync(HangGuard);

        await Assert.That(fake.LastInterruptTurnId).IsEqualTo("turn-1");
        await Assert.That(fake.ReceivedMethods.Count(m => m == "turn/start")).IsEqualTo(2);
        await runtime.DisposeAsync();
    }

    /// <summary>An Escape that lands while the turn/start is still unanswered has no turn id to send; it is held and
    /// sent for that turn as soon as the start names it.</summary>
    [Test]
    public async Task Escape_before_the_turn_start_is_answered_interrupts_that_turn_once_started() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true, HoldTurnStartResponse = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        var first = runtime.SendUserInputAsync("first");
        await WaitForMethodAsync(fake, "turn/start");

        await runtime.SendSpecialKeyAsync(SpecialKeys.Escape).WaitAsync(HangGuard);
        fake.HoldTurnStartResponse.SetResult();
        await first.WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.LastInterruptTurnId).IsEqualTo("turn-1");
        await runtime.DisposeAsync();
    }

    /// <summary>The held interrupt belongs to the pending start alone: when that start fails, the next turn runs
    /// uninterrupted.</summary>
    [Test]
    public async Task An_interrupt_held_for_a_turn_start_that_fails_is_dropped() {
        var fake = new FakeCodexAppServer {
            HoldTurnOpen = true, FailNextTurnStart = true, HoldTurnStartResponse = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        var first = runtime.SendUserInputAsync("first");
        await WaitForMethodAsync(fake, "turn/start");

        await runtime.SendSpecialKeyAsync(SpecialKeys.Escape).WaitAsync(HangGuard);
        fake.HoldTurnStartResponse.SetResult();
        await Assert.ThrowsAsync<CodexAppServerRpcException>(() => first.WaitAsync(HangGuard));
        await runtime.SendUserInputAsync("second").WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("barrier").WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/interrupt");
        await fake.CompleteHeldTurnAsync();
        await runtime.DisposeAsync();
    }

    static async Task WaitForMethodAsync(FakeCodexAppServer fake, string method) {
        var deadline = DateTime.UtcNow + HangGuard;
        while (!fake.ReceivedMethods.Contains(method) && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    /// <summary>A keep-agents restart kills Codex mid-turn; the resumed thread reports that turn still in progress and
    /// never ends it. The session records the interrupt marker for it once, so the server sees the turn over, and nothing
    /// re-runs it on the agent's side.</summary>
    [Test]
    [Arguments("inProgress", true)]
    [Arguments("completed", false)]
    [Arguments("interrupted", false)]
    public async Task A_resumed_thread_whose_last_turn_never_ended_records_the_interrupt_marker(string lastStatus, bool marked) {
        var fake = new FakeCodexAppServer {
            ResumeTurns = [
                new JsonObject { ["id"] = "turn-0", ["status"] = "completed", ["items"] = new JsonArray() },
                new JsonObject { ["id"] = "turn-9", ["status"] = lastStatus, ["items"] = new JsonArray() },
            ],
        };
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: "thread-abc"), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        var markers = DrainAvailable(runtime).Where(e => e.Text == "[Request interrupted by user]").ToList();

        await Assert.That(markers.Count).IsEqualTo(marked ? 1 : 0);
        if (marked) await Assert.That(markers[0].Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(fake.ReceivedMethods).DoesNotContain("turn/start");
        await runtime.DisposeAsync();
    }

    /// <summary>A clean keep stop interrupts the turn, so Codex 0.173 resumes it as `interrupted`, and the stopping daemon
    /// could not forward the marker. The turn the stop recorded as cut gets it once on resume; an interrupted turn the
    /// stop did not cut (the user's own Escape, marked when it happened) gets none.</summary>
    [Test]
    [Arguments("turn-9", "interrupted", "turn-9", true)]
    [Arguments("turn-9", "inProgress", "turn-9", true)]
    [Arguments("turn-9", "interrupted", null, false)]
    [Arguments("turn-9", "interrupted", "turn-8", false)]
    [Arguments("turn-9", "completed", "turn-9", false)]
    public async Task The_turn_a_keep_stop_cut_records_the_interrupt_marker_on_resume(string lastId, string lastStatus, string? cutTurnId, bool marked) {
        var fake = new FakeCodexAppServer {
            ResumeTurns = [new JsonObject { ["id"] = lastId, ["status"] = lastStatus, ["items"] = new JsonArray() }],
        };
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: "thread-abc", cutTurnId: cutTurnId), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        var markers = DrainAvailable(runtime).Count(e => e.Text == "[Request interrupted by user]");

        await Assert.That(markers).IsEqualTo(marked ? 1 : 0);
        await runtime.DisposeAsync();
    }

    /// <summary>The turn a keep stop records is the one the app server is running: named once its start answers, gone
    /// once it completes.</summary>
    [Test]
    public async Task The_in_flight_turn_is_the_running_one() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        IHostedAgentRuntime hosted = runtime;

        await Assert.That(hosted.InFlightTurnId).IsNull();
        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);
        await Assert.That(hosted.InFlightTurnId).IsEqualTo("turn-1");

        await fake.CompleteHeldTurnAsync();
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        await Assert.That(hosted.InFlightTurnId).IsNull();
        await runtime.DisposeAsync();
    }

    /// <summary>The resume marker is written by the read loop, the forward buffer's one writer, so it lands where the
    /// response did: ahead of whatever the app server streams after it.</summary>
    [Test]
    public async Task The_resume_marker_lands_before_what_the_app_server_streams_after_the_resume() {
        var fake = new FakeCodexAppServer {
            ResumeTurns = [new JsonObject { ["id"] = "turn-9", ["status"] = "inProgress", ["items"] = new JsonArray() }],
            NotifyAfterResume = ("item/completed", new JsonObject {
                ["threadId"] = "thread-abc", ["turnId"] = "turn-10",
                ["item"]     = new JsonObject { ["type"] = "agentMessage", ["id"] = "m1", ["text"] = "after the resume" },
            }),
        };
        var (runtime, _, _) = Build(_ => fake, Launch(resumeSessionId: "thread-abc"), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        var texts = new List<string?>();
        var deadline = DateTime.UtcNow + HangGuard;
        while (!texts.Contains("after the resume") && DateTime.UtcNow < deadline) {
            texts.AddRange(DrainAvailable(runtime).Select(e => e.Text));
            await Task.Delay(10);
        }

        await Assert.That(texts.IndexOf("[Request interrupted by user]")).IsGreaterThanOrEqualTo(0);
        await Assert.That(texts.IndexOf("[Request interrupted by user]")).IsLessThan(texts.IndexOf("after the resume"));
        await runtime.DisposeAsync();
    }

    /// <summary>A sub-thread's interrupted turn is not this agent's: only its own thread's turn end records the marker.</summary>
    [Test]
    [Arguments("thread-abc", true)]
    [Arguments("child-thread", false)]
    public async Task Only_the_agents_own_thread_records_the_interrupt_marker(string threadId, bool marked) {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await fake.SendNotificationAsync("turn/completed", new JsonObject {
            ["threadId"] = threadId, ["turn"] = new JsonObject { ["id"] = "x", ["status"] = "interrupted", ["items"] = new JsonArray() },
        });
        await fake.SendNotificationAsync("item/completed", new JsonObject {
            ["threadId"] = "thread-abc", ["turnId"] = "y",
            ["item"]     = new JsonObject { ["type"] = "agentMessage", ["id"] = "m2", ["text"] = "barrier" },
        });
        var texts = new List<string?>();
        var deadline = DateTime.UtcNow + HangGuard;
        while (!texts.Contains("barrier") && DateTime.UtcNow < deadline) {
            texts.AddRange(DrainAvailable(runtime).Select(e => e.Text));
            await Task.Delay(10);
        }

        await Assert.That(texts.Contains("barrier")).IsTrue();
        await Assert.That(texts.Contains("[Request interrupted by user]")).IsEqualTo(marked);
        await runtime.DisposeAsync();
    }

    /// <summary>A stop on a turn whose interrupt goes unanswered still closes the app server's stdin once the
    /// interrupt's bound passes, rather than waiting out the orchestrator's grace and being killed.</summary>
    [Test]
    public async Task A_graceful_stop_closes_stdin_when_the_interrupt_goes_unanswered() {
        var time = new FakeTimeProvider();
        var fake = new FakeCodexAppServer { HoldTurnOpen = true, OnInterrupt = InterruptReply.Unanswered };
        var (runtime, _, _) = Build(_ => fake, Launch(), time: time);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("first").WaitAsync(HangGuard);

        var stop = runtime.RequestGracefulStopAsync();
        var deadline = DateTime.UtcNow + HangGuard;
        while (fake.LastInterruptTurnId is null && DateTime.UtcNow < deadline) await Task.Delay(10);
        time.Advance(TimeSpan.FromSeconds(5));

        await stop.WaitAsync(HangGuard);
        await fake.InputClosed.WaitAsync(HangGuard);
        await runtime.DisposeAsync();
    }

    [Test]
    public async Task A_dispatched_inputs_recorded_user_message_carries_its_dispatch_and_earlier_same_text_inputs_none() {
        var fake = new FakeCodexAppServer { HoldTurnOpen = true, EchoUserMessages = true, HoldUserMessages = true };
        var (runtime, _, _) = Build(_ => fake, Launch(prompt: "same"), emitEnvelopes: true);
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();

        await runtime.SendDispatchedInputAsync("same", first).WaitAsync(HangGuard);
        await runtime.SendUserInputAsync("again").WaitAsync(HangGuard);
        await runtime.SendDispatchedInputAsync("again", second).WaitAsync(HangGuard);
        await fake.ReleaseUserMessagesAsync();

        var users = new List<AcpEventEnvelope>();
        using var cts = new CancellationTokenSource(HangGuard);
        while (users.Count < 4) {
            var env = await runtime.Envelopes.ReadAsync(cts.Token);
            if (env.Kind == AcpEventKind.UserMessage) users.Add(env);
        }

        await Assert.That(users.Select(u => (u.Text, u.DispatchId))).IsEquivalentTo(
            new (string?, Guid?)[] { ("same", null), ("same", first), ("again", null), ("again", second) },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);

        await fake.CompleteHeldTurnAsync();
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Initial_prompt_fires_the_first_turn_during_start() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(prompt: "kick off the review"));

        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods).Contains("turn/start");
        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Untrusted_kcap_hook_seeds_and_restarts_the_child() {
        var untrusted = new FakeCodexAppServer {
            HooksData = FakeCodexAppServer.HookData([
                ("sessionStart", "kcap hook --codex", "untrusted", "sha256:aa"),
                ("stop", "kcap hook --codex", "trusted", "sha256:b"),
                ("permissionRequest", "kcap hook --codex", "trusted", "sha256:c"),
            ]),
        };
        var trusted = new FakeCodexAppServer(); // second spawn sees a fully trusted set

        var (runtime, seeds, _) = Build(i => i == 0 ? untrusted : trusted, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        // Two spawns: the first with no seed, the second carrying a hooks.state override.
        await Assert.That(seeds.Count).IsEqualTo(2);
        await Assert.That(seeds[0]).IsNull();
        await Assert.That(seeds[1]).IsNotNull();
        await Assert.That(seeds[1]!).StartsWith("hooks.state={");
        await Assert.That(runtime.ThreadId).IsEqualTo("thread-abc");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Missing_critical_hook_fails_the_launch_closed() {
        var fake = new FakeCodexAppServer {
            HooksData = FakeCodexAppServer.HookData([
                ("sessionStart", "kcap hook --codex", "trusted", "sha256:a"),
                // no Stop, no PermissionRequest
            ]),
        };
        var (runtime, _, _) = Build(_ => fake, Launch());

        await Assert.ThrowsAsync<CodexHooksNotInstalledException>(
            () => runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard));

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Unexpected_approval_request_is_declined_on_the_wire() {
        var fake = new FakeCodexAppServer { InjectApprovalDuringTurn = true };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("review").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        // The client answered the approval with a valid decline result, never a JSON-RPC error.
        await Assert.That(fake.ApprovalResponse).IsNotNull();
        await Assert.That(fake.ApprovalResponse!.Value.GetProperty("decision").GetString()).IsEqualTo("decline");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Interactive_approval_is_forwarded_and_the_user_decision_is_returned_on_the_wire() {
        // An interactive launch (approvalPolicy != never) with a requestInteraction delegate routes the
        // server's approval request to the user and answers with their mapped decision — NOT the reviewer
        // decline. This proves the OnServerRequest wiring reaches the bridge end to end.
        var fake = new FakeCodexAppServer { InjectApprovalDuringTurn = true };
        var (runtime, _, _) = Build(_ => fake, Launch(approval: "on-request"),
            requestInteraction: (_, _) => Task.FromResult(
                new AcpInteractionDecision("allow", "accept", "Allow", null, null, null)));
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("do it").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ApprovalResponse).IsNotNull();
        await Assert.That(fake.ApprovalResponse!.Value.GetProperty("decision").GetString()).IsEqualTo("accept");

        await runtime.DisposeAsync();
    }

    /// A file-change approval names no file, so the card takes it from the item's start — with no policy configured.
    [Test]
    public async Task A_file_change_approval_shows_the_file_its_item_started_with() {
        var fake = new FakeCodexAppServer {
            InjectApprovalDuringTurn = true,
            ApprovalMethod = "item/fileChange/requestApproval",
            ApprovalItem = new JsonObject {
                ["type"] = "fileChange", ["id"] = "fc-1", ["status"] = "inProgress",
                ["changes"] = new JsonArray(new JsonObject {
                    ["path"] = "/tmp/wt/new.txt", ["kind"] = new JsonObject { ["type"] = "add" }, ["diff"] = "hello\n",
                }),
            },
        };
        AcpInteractionRequest? shown = null;
        var (runtime, _, _) = Build(_ => fake, Launch(approval: "on-request"),
            requestInteraction: (request, _) => {
                shown = request;
                return Task.FromResult(new AcpInteractionDecision("allow", "accept", "Allow", null, null, null));
            });
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("write it").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(shown).IsNotNull();
        await Assert.That(shown!.Value.ToolName).IsEqualTo("Write");
        await Assert.That(shown.Value.ToolInput?.Str("file_path")).IsEqualTo("/tmp/wt/new.txt");
        await Assert.That(fake.ApprovalResponse!.Value.GetProperty("decision").GetString()).IsEqualTo("accept");

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Token_usage_notification_is_captured() {
        var fake = new FakeCodexAppServer { EmitUsageOnTurn = (input: 120, output: 40, total: 160) };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("review").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(runtime.Usage).IsNotNull();
        await Assert.That(runtime.Usage!.Value.TotalTokens).IsEqualTo(160L);
        await Assert.That(runtime.Usage!.Value.InputTokens).IsEqualTo(120L);

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Turn_start_backpressure_is_retried_until_it_succeeds() {
        var fake = new FakeCodexAppServer { Fail32001TimesOnTurnStart = 2 };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        // Two -32001 rejections then success — the round still settles rather than throwing.
        await runtime.SendUserInputAsync("review").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(fake.ReceivedMethods.Count(m => m == "turn/start")).IsEqualTo(3);
        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Failed_turn_status_still_settles_the_round() {
        var fake = new FakeCodexAppServer { TurnStatus = "failed" };
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("review").WaitAsync(HangGuard);
        // A failed turn is still a completed round — WaitForTurnIdle must return, not hang.
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Local_raw_input_is_unsupported() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.SendRawInputAsync([1, 2, 3]));
        await Assert.That(runtime.EmitsTerminalOutput).IsFalse();

        await runtime.DisposeAsync();
    }

    // The orchestrator treats ReadOutputAsync ending as the finalize trigger, so it must NOT complete
    // until the runtime is terminal — otherwise every reviewer is killed seconds after launch.
    [Test]
    public async Task ReadOutput_does_not_complete_until_the_runtime_is_terminal() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await using var e = runtime.ReadOutputAsync().GetAsyncEnumerator();
        var moveNext = e.MoveNextAsync().AsTask();

        // Still live: the stream must not end while the runtime is running.
        var early = await moveNext.FinishedWithinAsync(TimeSpan.FromMilliseconds(300), TimeProvider.System);
        await Assert.That(early).IsFalse();

        await runtime.DisposeAsync();
        // Terminal now: the stream ends (no bytes ever, EmitsTerminalOutput=false).
        await Assert.That(await moveNext.WaitAsync(HangGuard)).IsFalse();
    }

    // The hook-trust seed-and-restart tears down child 1; its read-loop end must NOT trip the
    // whole-runtime terminal signal, or a round on child 2 would report idle immediately.
    [Test]
    public async Task A_round_after_the_hook_seed_restart_still_settles_from_turn_completed() {
        var untrusted = new FakeCodexAppServer {
            HooksData = FakeCodexAppServer.HookData([
                ("sessionStart", "kcap hook --codex", "untrusted", "sha256:aa"),
                ("stop", "kcap hook --codex", "trusted", "sha256:b"),
                ("permissionRequest", "kcap hook --codex", "trusted", "sha256:c"),
            ]),
        };
        var trusted = new FakeCodexAppServer();
        var (runtime, _, fakeAt) = Build(i => i == 0 ? untrusted : trusted, Launch());
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("review").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        // The turn ran against child 2 (the trusted respawn), and the round genuinely settled.
        await Assert.That(fakeAt(1).ReceivedMethods).Contains("turn/start");
        await runtime.DisposeAsync();
    }

    [Test]
    public async Task Requested_effort_is_mapped_and_passed_on_turn_start() {
        var fake = new FakeCodexAppServer();
        var (runtime, _, _) = Build(_ => fake, Launch(effort: "max"));
        await runtime.StartAsync(CancellationToken.None).WaitAsync(HangGuard);

        await runtime.SendUserInputAsync("review").WaitAsync(HangGuard);
        await runtime.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        // "max" maps to "xhigh", mirroring the PTY launcher.
        await Assert.That(fake.LastTurnEffort).IsEqualTo("xhigh");
        await runtime.DisposeAsync();
    }

    // The daemon reports "app-server" only for the app-server codex runtime.
    [Test]
    public async Task AgentInstance_reports_app_server_transport_for_the_app_server_runtime() {
        var (runtime, _, _) = Build(_ => new FakeCodexAppServer(), Launch());
        var agent = new AgentInstance(
            "a1", null, null, null, "/r", "codex", runtime,
            new WorktreeInfo("/r", "", "/r", IsStandalone: true), new CancellationTokenSource()) {
            ActivityClock = new AgentActivityClock(TimeProvider.System),
            CreatedAt     = DateTime.UtcNow,
            LastOutputAt  = DateTime.UtcNow
        };

        await Assert.That(agent.RuntimeTransport).IsEqualTo(CodexTransportDecision.AppServer);
        await runtime.DisposeAsync();
    }
}
