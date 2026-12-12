using System.Runtime.CompilerServices;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

/// <summary>What the <c>agy</c> runtime takes from agy's own conversation store: the model a launch on agy's default
/// ran on, read once a turn's process has exited, and the text a read returned.</summary>
public class AntigravityConversationStoreRuntimeTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    const string Conversation = "8fd8071d-fe3d-46b6-aeb2-e5ccf8b7eb48";

    const string Init = $$$"""{"event":"init","conversation_id":"{{{Conversation}}}","init":{"cwd":"/w"}}""";

    const string Generation =
        """{"event":"step_update","step_update":{"step_index":1,"state":"DONE","step_type":"agent_response","text_delta":"a","usage":{"input_tokens":2448,"output_tokens":147,"thinking_tokens":104,"cache_read_tokens":13431,"total_tokens":2595}}}""";

    const string LaterText = """{"event":"step_update","step_update":{"step_index":2,"state":"DONE","step_type":"agent_response","text_delta":"b"}}""";

    const string ReadActive =
        """{"event":"step_update","step_update":{"step_index":3,"state":"ACTIVE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"read_file","parameters":{"Path":"/w/c.txt","StartLine":2,"EndLine":3}}}}""";

    const string ReadDone =
        """{"event":"step_update","step_update":{"step_index":3,"state":"DONE","step_type":"tool","tool_name":"read_file","tool_info":{"name":"read_file","parameters":{"Path":"/w/c.txt","StartLine":2,"EndLine":3},"output":"5 lines, 15 bytes"}}}""";

    // The result repeats the whole conversation's usage, which is never counted.
    const string Result =
        $$$$"""{"event":"result","result":{"conversation_id":"{{{{Conversation}}}}","status":"SUCCESS","usage":{"input_tokens":17933,"output_tokens":506,"thinking_tokens":447,"cache_read_tokens":13431,"total_tokens":18439}}}""";

    sealed class ScriptedTurn(string[] lines, bool blockAfter) : IAgyTurnProcess {
        public int  Pid       => 4243;
        public bool HasExited { get; private set; }
        public int? ExitCode  { get; private set; }

        readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Blocked => _blocked.Task;

        public async IAsyncEnumerable<string> ReadLinesAsync([EnumeratorCancellation] CancellationToken ct) {
            foreach (var line in lines) yield return line;

            if (blockAfter) {
                _blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            HasExited = true;
            ExitCode  = 0;
        }

        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;

        public Task TerminateAsync(TimeSpan? timeout = null) {
            HasExited = true;
            ExitCode ??= -1;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class FakeStore(string? model, IReadOnlyDictionary<long, string>? results = null) : IAgyConversationStore {
        public string? Model { get; set; } = model;

        public Func<bool>? Exited { get; set; }

        public List<(string Conversation, bool Exited)> ModelReads { get; } = [];

        public List<(string Conversation, long Step)> ResultReads { get; } = [];

        public string? LatestModel(string conversationId) {
            ModelReads.Add((conversationId, Exited?.Invoke() ?? false));
            return Model;
        }

        public string? ToolResultText(string conversationId, long stepIndex) {
            ResultReads.Add((conversationId, stepIndex));
            return results?.GetValueOrDefault(stepIndex);
        }
    }

    sealed class Turns(params (string[] Lines, bool Block)[] turns) {
        public readonly List<ScriptedTurn> Spawned = [];

        public Task<IAgyTurnProcess> Spawn(string prompt, string? conversationId, CancellationToken ct) {
            lock (Spawned) {
                var (lines, block) = turns[Math.Min(Spawned.Count, turns.Length - 1)];
                var turn           = new ScriptedTurn(lines, block);
                Spawned.Add(turn);

                return Task.FromResult<IAgyTurnProcess>(turn);
            }
        }

        public bool LastExited {
            get {
                lock (Spawned) return Spawned[^1].HasExited;
            }
        }
    }

    static AntigravityHostedAgentRuntime Runtime(Turns turns, FakeStore store, string? model = null, TimeSpan? turnDeadline = null) {
        store.Exited = () => turns.LastExited;

        return new(spawnTurn: turns.Spawn, logger: NullLogger.Instance, timeProvider: TimeProvider.System, model: model,
            turnDeadline: turnDeadline, conversationStore: store);
    }

    static string[] Barrier => [Init, Result];

    /// <summary>Everything the first turn emitted: a second input's user message is written only once the first
    /// turn, its end included, has finished.</summary>
    static async Task<List<AcpEventEnvelope>> FirstTurn(AntigravityHostedAgentRuntime rt) {
        await rt.SendUserInputAsync("go").WaitAsync(HangGuard);
        await rt.SendUserInputAsync("barrier").WaitAsync(HangGuard);

        return await Until(rt, e => e is { Kind: AcpEventKind.UserMessage, Text: "barrier" });
    }

    static async Task<List<AcpEventEnvelope>> Until(AntigravityHostedAgentRuntime rt, Func<AcpEventEnvelope, bool> stop) {
        using var cts = new CancellationTokenSource(HangGuard);
        var seen = new List<AcpEventEnvelope>();

        while (true) {
            var env = await rt.Envelopes.ReadAsync(cts.Token);
            if (stop(env)) return seen;
            seen.Add(env);
        }
    }

    static IEnumerable<AcpEventEnvelope> Tokens(IEnumerable<AcpEventEnvelope> envelopes) =>
        envelopes.Where(e => e.Kind == AcpEventKind.TokenUsage);

    [Test]
    public async Task A_default_model_launch_counts_its_tokens_under_the_stored_model_once_the_turn_exits() {
        var store = new FakeStore("gemini-4-carbon");
        await using var rt = Runtime(new Turns(([Init, Generation, LaterText, Result], false), (Barrier, false)), store);

        var turn = await FirstTurn(rt);

        var tokens = Tokens(turn).Single();
        await Assert.That((tokens.Model, tokens.UsageInputTokens, tokens.UsageCachedInputTokens, tokens.UsageOutputTokens, tokens.UsageReasoningTokens))
            .IsEqualTo(("gemini-4-carbon", 15879L, 13431L, 147L, 104L));
        await Assert.That(turn.IndexOf(tokens)).IsGreaterThan(turn.FindIndex(e => e is { Kind: AcpEventKind.AssistantText, Text: "b" }));
        await Assert.That(store.ModelReads[0]).IsEqualTo((Conversation, true));
    }

    /// <summary>Only the first turn waits: a later one counts each generation as it reports it, under the model the
    /// first turn learned, and no generation is counted twice.</summary>
    [Test]
    public async Task A_later_turn_counts_its_tokens_as_they_come_and_each_generation_once() {
        var store = new FakeStore("gemini-4-carbon");
        await using var rt = Runtime(new Turns(([Init, Generation, LaterText, Result], false)), store);

        await rt.SendUserInputAsync("one").WaitAsync(HangGuard);
        await rt.SendUserInputAsync("two").WaitAsync(HangGuard);
        await rt.SendUserInputAsync("barrier").WaitAsync(HangGuard);
        var all = await Until(rt, e => e is { Kind: AcpEventKind.UserMessage, Text: "barrier" });

        var second = all.Skip(all.FindIndex(e => e is { Kind: AcpEventKind.UserMessage, Text: "two" })).ToList();
        await Assert.That(Tokens(all).Count()).IsEqualTo(2);
        await Assert.That(second.Select(e => e.Kind).Where(k => k is AcpEventKind.Usage or AcpEventKind.TokenUsage or AcpEventKind.AssistantText))
            .IsEquivalentTo([AcpEventKind.AssistantText, AcpEventKind.Usage, AcpEventKind.TokenUsage, AcpEventKind.AssistantText], CollectionOrdering.Matching);
        await Assert.That(second.Single(e => e.Kind == AcpEventKind.Usage).Model).IsEqualTo("gemini-4-carbon");
    }

    [Test]
    public async Task A_launch_given_a_model_counts_inline_and_never_reads_the_store_for_one() {
        var store = new FakeStore("gemini-4-carbon");
        await using var rt = Runtime(new Turns(([Init, Generation, LaterText, Result], false), (Barrier, false)), store, model: "gemini-4-neon");

        var turn = await FirstTurn(rt);

        await Assert.That(Tokens(turn).Single().Model).IsEqualTo("gemini-4-neon");
        await Assert.That(turn.IndexOf(Tokens(turn).Single())).IsLessThan(turn.FindIndex(e => e is { Kind: AcpEventKind.AssistantText, Text: "b" }));
        await Assert.That(store.ModelReads).IsEmpty();
    }

    [Test]
    public async Task Held_tokens_are_not_counted_when_the_store_names_no_model() {
        var store = new FakeStore(null);
        await using var rt = Runtime(new Turns(([Init, Generation, Result], false), (Barrier, false)), store);

        var turn = await FirstTurn(rt);

        await Assert.That(Tokens(turn)).IsEmpty();
        await Assert.That(turn.Single(e => e.Kind == AcpEventKind.Usage).ContextUsedTokens).IsEqualTo(15879L);
    }

    [Test]
    public async Task An_interrupted_turn_counts_the_generations_it_finished() {
        var store = new FakeStore("gemini-4-carbon");
        var turns = new Turns(([Init, Generation], true), (Barrier, false));
        await using var rt = Runtime(turns, store);

        await rt.SendUserInputAsync("go").WaitAsync(HangGuard);
        await Until(rt, e => e.Kind == AcpEventKind.Usage);
        await turns.Spawned[0].Blocked.WaitAsync(HangGuard);
        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);
        await rt.SendUserInputAsync("barrier").WaitAsync(HangGuard);

        var rest = await Until(rt, e => e is { Kind: AcpEventKind.UserMessage, Text: "barrier" });

        await Assert.That(Tokens(rest).Single().Model).IsEqualTo("gemini-4-carbon");
        await Assert.That(store.ModelReads[0]).IsEqualTo((Conversation, true));
    }

    [Test]
    public async Task A_turn_past_its_deadline_counts_the_generations_it_finished_before_the_transcript_closes() {
        var store = new FakeStore("gemini-4-carbon");
        await using var rt = Runtime(new Turns(([Init, Generation], true)), store, turnDeadline: TimeSpan.FromMilliseconds(200));

        await rt.SendUserInputAsync("go").WaitAsync(HangGuard);

        using var cts = new CancellationTokenSource(HangGuard);
        var all = new List<AcpEventEnvelope>();
        await foreach (var env in rt.Envelopes.ReadAllAsync(cts.Token)) all.Add(env);

        await Assert.That(Tokens(all).Single().Model).IsEqualTo("gemini-4-carbon");
        await Assert.That(rt.HasExited).IsTrue();
    }

    [Test]
    public async Task A_read_records_the_text_agy_stored_for_it() {
        var store = new FakeStore(null, new Dictionary<long, string> { [3] = "Showing lines 2-3 of 5\n2: c2\n3: c3" });
        await using var rt = Runtime(new Turns(([Init, ReadActive, ReadDone, Result], false), (Barrier, false)), store);

        var turn = await FirstTurn(rt);

        var result = turn.Single(e => e.Kind == AcpEventKind.ToolResult);
        await Assert.That((result.ToolCallId, result.ToolResult, result.ToolIsError)).IsEqualTo(("3", "Showing lines 2-3 of 5\n2: c2\n3: c3", false));
        await Assert.That(store.ResultReads).IsEquivalentTo([(Conversation, 3L)]);
    }
}
