using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Codex;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>A subagent's notifications share the hosted agent's connection and differ only by thread. The sequences
/// are the ones codex app-server 0.177.4 sends.</summary>
public class CodexSubagentNotificationTests {
    const string Main      = "11111111-1111-7111-8111-111111111111";
    const string Sub       = "22222222-2222-7222-8222-222222222222";
    const string Inner     = "33333333-3333-7333-8333-333333333333";
    const string SubAgent  = "22222222222272228222222222222222";
    const string InnerAgent = "33333333333373338333333333333333";

    readonly CodexNotificationMapper _mapper = new(() => "gpt-main", () => Main, NullLogger.Instance, TimeProvider.System);

    IReadOnlyList<AcpEventEnvelope> Map(string method, JsonObject @params) =>
        _mapper.Map(method, System.Text.Json.JsonElement.Parse(@params.ToJsonString()));

    List<AcpEventEnvelope> Item(string thread, JsonObject item) => [.. Started(thread, item), .. Completed(thread, item)];

    IReadOnlyList<AcpEventEnvelope> Started(string thread, JsonObject item) =>
        Map("item/started", new JsonObject { ["threadId"] = thread, ["turnId"] = "u", ["startedAtMs"] = 1_700_000_000_000, ["item"] = item.DeepClone() });

    IReadOnlyList<AcpEventEnvelope> Completed(string thread, JsonObject item) =>
        Map("item/completed", new JsonObject { ["threadId"] = thread, ["turnId"] = "u", ["completedAtMs"] = 1_700_000_001_000, ["item"] = item.DeepClone() });

    IReadOnlyList<AcpEventEnvelope> Turn(string method, string thread, string status = "inProgress") =>
        Map(method, new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-" + thread[..4], ["status"] = status } });

    static JsonObject Activity(string kind, string agentThread, string path, string id, string? model = null) => new() {
        ["type"] = "subAgentActivity", ["id"] = id, ["kind"] = kind, ["agentThreadId"] = agentThread, ["agentPath"] = path, ["model"] = model,
    };

    static JsonObject Collab(string tool, string status, string id, string? receiver = null, string? prompt = null, string? model = null) => new() {
        ["type"] = "collabAgentToolCall", ["id"] = id, ["tool"] = tool, ["status"] = status, ["senderThreadId"] = Main,
        ["receiverThreadIds"] = receiver is null ? new JsonArray() : new JsonArray(receiver), ["prompt"] = prompt, ["model"] = model,
        ["agentsStates"] = new JsonObject(),
    };

    static JsonObject Message(string id, string text) => new() { ["type"] = "agentMessage", ["id"] = id, ["text"] = text };

    static JsonObject Command(string id) => new() {
        ["type"] = "commandExecution", ["id"] = id, ["command"] = "cat a.txt", ["cwd"] = "/repo", ["status"] = "completed", ["exitCode"] = 0,
        ["aggregatedOutput"] = "a",
    };

    static string Lifecycle(AcpEventEnvelope e) => $"{e.Kind}:{e.AgentId}:{e.AgentType}";

    static List<string> Lifecycles(IEnumerable<AcpEventEnvelope> envelopes) =>
        [.. envelopes.Where(e => e.Kind is AcpEventKind.SubagentStarted or AcpEventKind.SubagentCompleted).Select(Lifecycle)];

    static List<string?> OpenCalls(IEnumerable<AcpEventEnvelope> envelopes) {
        var all = envelopes.Where(e => !e.Ephemeral).ToList();
        return [.. all.Where(e => e.Kind == AcpEventKind.ToolCall).Select(e => e.ToolCallId)
            .Except(all.Where(e => e.Kind == AcpEventKind.ToolResult).Select(e => e.ToolCallId))];
    }

    /// The agent id is the one the rollout scan and the importer give the same thread, so an import adds no second one.
    [Test]
    public async Task A_spawned_thread_starts_and_finishes_one_subagent() {
        List<AcpEventEnvelope> seen = [
            .. Item(Main, Activity("started", Sub, "/root/reader", "call-1")),
            .. Turn("turn/started", Sub),
            .. Started(Main, Activity("completed", Sub, "/root/reader", "done-1")),
            .. Turn("turn/completed", Sub, "completed"),
            .. Completed(Main, Activity("completed", Sub, "/root/reader", "done-1")),
        ];

        await Assert.That(Lifecycles(seen)).IsEquivalentTo(
            [$"subagent_started:{SubAgent}:reader", $"subagent_completed:{SubAgent}:"], CollectionOrdering.Matching);
        await Assert.That(OpenCalls(seen)).IsEmpty();
        await Assert.That(seen.Where(e => e.Kind == AcpEventKind.SubagentStarted).All(e => e.TimestampIso is not null)).IsTrue();
    }

    [Test]
    public async Task A_subagents_content_carries_its_agent_id_and_the_main_agents_carries_none() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1"));

        List<AcpEventEnvelope> sub = [
            .. Completed(Sub, new JsonObject { ["type"] = "userMessage", ["id"] = "p1", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "read a" }) }),
            .. Completed(Sub, new JsonObject { ["type"] = "reasoning", ["id"] = "r1", ["content"] = new JsonArray("think"), ["summary"] = new JsonArray() }),
            .. Item(Sub, Command("c1")),
            .. Map("item/agentMessage/delta", new JsonObject { ["threadId"] = Sub, ["itemId"] = "m1", ["delta"] = "do" }),
            .. Completed(Sub, Message("m1", "done")),
        ];
        List<AcpEventEnvelope> main = [.. Item(Main, Command("c2")), .. Completed(Main, Message("m2", "ok"))];

        await Assert.That(sub.Select(e => e.Kind)).IsEquivalentTo([
            AcpEventKind.UserMessage, AcpEventKind.AssistantThinking, AcpEventKind.ToolCall, AcpEventKind.ToolResult,
            AcpEventKind.AssistantText, AcpEventKind.AssistantText,
        ], CollectionOrdering.Matching);
        await Assert.That(sub.All(e => e.AgentId == SubAgent)).IsTrue();
        await Assert.That(main.All(e => e.AgentId is null)).IsTrue();
    }

    /// The second start has no started activity: the agent is messaged, and its thread opens another turn.
    [Test]
    public async Task A_finished_subagent_that_is_messaged_again_runs_again() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1"));
        Turn("turn/started", Sub);
        Turn("turn/completed", Sub, "completed");

        List<AcpEventEnvelope> seen = [
            .. Item(Main, Activity("interacted", Sub, "/root/reader", "call-2")),
            .. Turn("turn/started", Sub),
            .. Completed(Sub, Message("m2", "again")),
            .. Turn("turn/completed", Sub, "completed"),
        ];

        await Assert.That(Lifecycles(seen)).IsEquivalentTo(
            [$"subagent_started:{SubAgent}:reader", $"subagent_completed:{SubAgent}:"], CollectionOrdering.Matching);
        await Assert.That(OpenCalls(seen)).IsEmpty();
    }

    /// Codex answers an interrupt with the activity and the thread's interrupted turn, and never with completed.
    [Test]
    public async Task An_interrupted_subagent_finishes_with_its_turn() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1"));
        Turn("turn/started", Sub);

        List<AcpEventEnvelope> seen = [
            .. Item(Main, Activity("interrupted", Sub, "/root/reader", "call-2")),
            .. Turn("turn/completed", Sub, "interrupted"),
        ];

        await Assert.That(Lifecycles(seen)).IsEquivalentTo([$"subagent_completed:{SubAgent}:"]);
        await Assert.That(OpenCalls(seen)).IsEmpty();
    }

    /// The turn's status is the only word on how a run ended, and a run that went well needs none.
    [Test]
    [Arguments("interrupted", "interrupted")]
    [Arguments("failed", "failed")]
    [Arguments("completed", null)]
    public async Task A_runs_end_says_when_it_did_not_complete(string status, string? reason) {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1"));

        await Assert.That(Turn("turn/completed", Sub, status).Single().EndReason).IsEqualTo(reason);
    }

    /// The completed activity's second notification can arrive after the next run's turn has started.
    [Test]
    public async Task A_late_finish_notification_does_not_end_the_next_run() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1"));
        Started(Main, Activity("completed", Sub, "/root/reader", "done-1"));
        Turn("turn/completed", Sub, "completed");
        Turn("turn/started", Sub);

        await Assert.That(Completed(Main, Activity("completed", Sub, "/root/reader", "done-1"))).IsEmpty();
    }

    /// A subagent started by a subagent is announced on its parent's thread, and keeps its own id there.
    [Test]
    public async Task A_subagent_of_a_subagent_is_its_own_subagent() {
        Item(Main, Activity("started", Sub, "/root/outer", "call-1"));

        var spawned = Item(Sub, Activity("started", Inner, "/root/outer/inner", "call-2"));
        var content = Completed(Inner, Message("m1", "inner"));

        await Assert.That(Lifecycles(spawned)).IsEquivalentTo([$"subagent_started:{InnerAgent}:inner"]);
        await Assert.That(spawned.Single(e => e.Kind == AcpEventKind.ToolCall).AgentId).IsEqualTo(SubAgent);
        await Assert.That(content.Single().AgentId).IsEqualTo(InnerAgent);
    }

    /// A subagent's message to the agent that started it names the hosted agent's own thread.
    [Test]
    public async Task A_message_to_the_hosted_agent_does_not_make_it_a_subagent() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1"));

        var seen = Item(Sub, Activity("interacted", Main, "/root", "call-2"));
        var turn = Turn("turn/started", Main);

        await Assert.That(Lifecycles([.. seen, .. turn])).IsEmpty();
        await Assert.That(OpenCalls(seen)).IsEmpty();
        await Assert.That(Completed(Main, Message("m1", "ok")).Single().AgentId).IsNull();
    }

    /// A resumed session knows nothing of the subagents it had, and Codex names one again only as it is messaged.
    [Test]
    public async Task A_subagent_from_before_a_resume_starts_when_it_is_messaged() {
        List<AcpEventEnvelope> seen = [
            .. Item(Main, Activity("interacted", Sub, "/root/reader", "call-1")),
            .. Turn("turn/started", Sub),
            .. Completed(Sub, Message("m1", "hi")),
        ];

        await Assert.That(Lifecycles(seen)).IsEquivalentTo([$"subagent_started:{SubAgent}:reader"]);
        await Assert.That(seen.Single(e => e.Kind == AcpEventKind.AssistantText).AgentId).IsEqualTo(SubAgent);
    }

    /// Codex runs threads that are not the agent's subagents, such as its approval reviewer.
    [Test]
    public async Task A_thread_nothing_named_as_a_subagent_is_not_recorded() {
        List<AcpEventEnvelope> seen = [
            .. Turn("turn/started", Sub),
            .. Item(Sub, Command("c1")),
            .. Completed(Sub, Message("m1", "approved")),
            .. Turn("turn/completed", Sub, "completed"),
        ];

        await Assert.That(seen).IsEmpty();
    }

    /// Models without named subagents report a spawn as a tool call, which names the thread only once it completes.
    [Test]
    public async Task A_spawn_tool_call_starts_the_subagent_its_result_names() {
        List<AcpEventEnvelope> seen = [
            .. Started(Main, Collab("spawnAgent", "inProgress", "call-1", prompt: "read a")),
            .. Completed(Main, Collab("spawnAgent", "completed", "call-1", Sub, "read a", "gpt-sub")),
            .. Turn("turn/started", Sub),
            .. Completed(Sub, Message("m1", "a")),
            .. Turn("turn/completed", Sub, "completed"),
        ];

        await Assert.That(Lifecycles(seen)).IsEquivalentTo(
            [$"subagent_started:{SubAgent}:subagent", $"subagent_completed:{SubAgent}:"], CollectionOrdering.Matching);
        await Assert.That(OpenCalls(seen)).IsEmpty();
        var call = seen.Single(e => e.Kind == AcpEventKind.ToolCall);
        await Assert.That(call.ToolName).IsEqualTo("spawn_agent");
        await Assert.That(call.ToolInputJson!).Contains("read a");
    }

    [Test]
    public async Task A_failed_spawn_starts_nothing() {
        List<AcpEventEnvelope> seen = [
            .. Started(Main, Collab("spawnAgent", "inProgress", "call-1", prompt: "read a")),
            .. Completed(Main, Collab("spawnAgent", "failed", "call-1", prompt: "read a")),
        ];

        await Assert.That(Lifecycles(seen)).IsEmpty();
        await Assert.That(seen.Single(e => e.Kind == AcpEventKind.ToolResult).ToolIsError).IsTrue();
    }

    /// The names are the ones the same calls carry in a Codex rollout.
    [Test]
    [Arguments("wait", "wait_agent")]
    [Arguments("sendInput", "send_input")]
    [Arguments("followupTask", "followup_task")]
    [Arguments("closeAgent", "close_agent")]
    public async Task A_collaboration_call_opens_and_closes_under_its_rollout_name(string tool, string name) {
        var open = Started(Main, Collab(tool, "inProgress", "call-1"));
        var done = Completed(Main, Collab(tool, "completed", "call-1"));

        await Assert.That(open.Single().ToolName).IsEqualTo(name);
        await Assert.That(open.Single().ToolInputJson).IsEqualTo("{}");
        await Assert.That(OpenCalls([.. open, .. done])).IsEmpty();
        await Assert.That(_mapper.UnmappedKindCount).IsEqualTo(0);
    }

    /// The server adds a subagent's own usage to the session only at its first finish, which loses a later run's and
    /// an unfinished one's. The agent's usage has no such gap, so every thread's is counted there.
    [Test]
    public async Task A_subagents_usage_is_counted_as_the_agents_under_the_subagents_model() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1", model: "gpt-sub"));

        var usage = Usage(Sub, total: 30, last: 30).Single(e => e.Kind == AcpEventKind.TokenUsage);

        await Assert.That(usage.AgentId).IsNull();
        await Assert.That(usage.Model).IsEqualTo("gpt-sub");
        await Assert.That(usage.UsageInputTokens).IsEqualTo(30L);
    }

    [Test]
    public async Task A_rerouted_subagents_later_usage_is_under_the_model_it_moved_to() {
        Item(Main, Activity("started", Sub, "/root/reader", "call-1", model: "gpt-sub"));

        var rerouted = Map("model/rerouted", new JsonObject { ["threadId"] = Sub, ["turnId"] = "u", ["fromModel"] = "gpt-sub", ["toModel"] = "gpt-elsewhere" });

        await Assert.That(rerouted).IsEmpty();
        await Assert.That(Usage(Sub, total: 30, last: 30).Single(e => e.Kind == AcpEventKind.TokenUsage).Model).IsEqualTo("gpt-elsewhere");
    }

    /// A resumed subagent's first reading is everything it used since it was created, most of it counted already.
    [Test]
    public async Task A_resumed_subagents_first_reading_counts_its_last_call_alone() {
        Item(Main, Activity("interacted", Sub, "/root/reader", "call-1"));

        var counted = new[] { Usage(Sub, total: 101_000, last: 21_000), Usage(Sub, total: 122_000, last: 21_000) }
            .SelectMany(r => r).Where(e => e.Kind == AcpEventKind.TokenUsage).Select(e => e.UsageInputTokens);

        await Assert.That(counted).IsEquivalentTo(new long?[] { 21_000, 21_000 });
    }

    IReadOnlyList<AcpEventEnvelope> Usage(string thread, long total, long last) =>
        Map("thread/tokenUsage/updated", new JsonObject {
            ["threadId"] = thread, ["turnId"] = "u",
            ["tokenUsage"] = new JsonObject { ["total"] = Tokens(total), ["last"] = Tokens(last), ["modelContextWindow"] = 258_400 },
        });

    static JsonObject Tokens(long input) => new() {
        ["inputTokens"] = input, ["cachedInputTokens"] = 0, ["outputTokens"] = 0, ["reasoningOutputTokens"] = 0, ["totalTokens"] = input,
    };
}
