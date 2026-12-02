using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using static Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.AntigravityRuntimeFakes;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

public class AntigravityInterruptTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    sealed class Spawns(params FakeTurn[] turns) {
        public readonly List<(FakeAgyTurnProcess Process, string? ConversationId)> Seen = [];

        public bool SurvivesKill { get; init; }

        public Task<IAgyTurnProcess> Spawn(string prompt, string? conversationId, CancellationToken ct) {
            lock (Seen) {
                var process = new FakeAgyTurnProcess(turns[Math.Min(Seen.Count, turns.Length - 1)], FixedConversationId) { SurvivesKill = SurvivesKill };
                Seen.Add((process, conversationId));

                return Task.FromResult<IAgyTurnProcess>(process);
            }
        }

        public int Count {
            get {
                lock (Seen) return Seen.Count;
            }
        }
    }

    static AntigravityHostedAgentRuntime Runtime(Spawns spawns) =>
        new(spawnTurn: spawns.Spawn, logger: NullLogger.Instance, timeProvider: TimeProvider.System);

    static async Task<AcpEventEnvelope> NextOf(AntigravityHostedAgentRuntime rt, string kind) {
        using var cts = new CancellationTokenSource(HangGuard);

        while (true) {
            var env = await rt.Envelopes.ReadAsync(cts.Token);
            if (env.Kind == kind) return env;
        }
    }

    [Test]
    public async Task Escape_mid_turn_kills_the_turn_and_the_next_input_resumes_the_conversation() {
        var spawns = new Spawns(FakeTurn.ToolCallNeverEnds, FakeTurn.Normal);
        await using var rt = Runtime(spawns);

        await rt.SendUserInputAsync("sleep 120").WaitAsync(HangGuard);
        await Assert.That((await NextOf(rt, AcpEventKind.ToolCall)).ToolCallId).IsEqualTo("3");

        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);

        var settled = await NextOf(rt, AcpEventKind.ToolResult);
        await Assert.That((settled.ToolCallId, settled.ToolResult, settled.ToolIsError))
            .IsEqualTo(("3", "[Request interrupted by user for tool use]", true));
        await rt.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        await Assert.That(spawns.Seen[0].Process.TerminateCalls).IsGreaterThanOrEqualTo(1);
        await Assert.That(rt.HasExited).IsFalse();
        await Assert.That(rt.ExitCode).IsNull();

        await rt.SendUserInputAsync("next").WaitAsync(HangGuard);
        await NextOf(rt, AcpEventKind.UserMessage);
        await rt.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(spawns.Count).IsEqualTo(2);
        await Assert.That(spawns.Seen[1].ConversationId).IsEqualTo(FixedConversationId);
        await Assert.That(rt.HasExited).IsFalse();
    }

    /// <summary>A turn child that outlives the interrupt's kill still holds the agent's home, so the agent ends
    /// instead of taking another turn beside it.</summary>
    [Test]
    public async Task An_interrupted_turn_whose_child_survives_ends_the_agent() {
        var spawns = new Spawns(FakeTurn.ToolCallNeverEnds) { SurvivesKill = true };
        await using var rt = Runtime(spawns);

        await rt.SendUserInputAsync("sleep 120").WaitAsync(HangGuard);
        await NextOf(rt, AcpEventKind.ToolCall);

        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);
        await rt.WaitForExitAsync(HangGuard);

        await Assert.That(rt.HasExited).IsTrue();
        await Assert.That(spawns.Count).IsEqualTo(1);
    }

    /// <summary>An interrupt that lands after the turn's own <c>result</c> loses the race: the turn ends as an
    /// ordinary finished one, with nothing settled as interrupted.</summary>
    [Test]
    public async Task An_escape_after_the_turns_result_leaves_an_ordinary_finished_turn() {
        var spawns = new Spawns(FakeTurn.ResultThenNeverEnds);
        await using var rt = Runtime(spawns);

        await rt.SendUserInputAsync("work").WaitAsync(HangGuard);
        await NextOf(rt, AcpEventKind.ToolCall);
        await spawns.Seen[0].Process.Blocked.WaitAsync(HangGuard);

        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);
        await rt.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(rt.HasExited).IsFalse();
        await Assert.That(spawns.Seen[0].Process.TerminateCalls).IsGreaterThanOrEqualTo(1).Because("the child outlived its result and must be killed");
        await Assert.That(rt.Envelopes.TryRead(out var extra)).IsFalse().Because($"unexpected {extra.Kind} {extra.ToolResult}");

        await rt.TerminateAsync(TimeSpan.FromSeconds(5)).WaitAsync(HangGuard);
        await Assert.That(rt.ExitCode).IsEqualTo(0);
    }

    [Test]
    public async Task A_second_escape_and_one_after_the_interrupted_turn_ended_are_harmless() {
        var spawns = new Spawns(FakeTurn.ToolCallNeverEnds, FakeTurn.Normal);
        await using var rt = Runtime(spawns);

        await rt.SendUserInputAsync("sleep 120").WaitAsync(HangGuard);
        await NextOf(rt, AcpEventKind.ToolCall);

        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);
        await rt.SendSpecialKeyAsync("escape").WaitAsync(HangGuard);
        await NextOf(rt, AcpEventKind.ToolResult);
        await rt.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);
        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);

        await rt.SendUserInputAsync("next").WaitAsync(HangGuard);
        await NextOf(rt, AcpEventKind.UserMessage);
        await rt.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(spawns.Count).IsEqualTo(2);
        await Assert.That(spawns.Seen[1].Process.TerminateCalls).IsEqualTo(0);
        await Assert.That(rt.HasExited).IsFalse();
    }

    [Test]
    public async Task Escape_while_idle_is_a_no_op() {
        var spawns = new Spawns(FakeTurn.Normal);
        await using var rt = Runtime(spawns);
        await rt.SendUserInputAsync("hello").WaitAsync(HangGuard);
        await rt.WaitForConversationIdAsync(CancellationToken.None).WaitAsync(HangGuard);
        await rt.WaitForTurnIdleAsync(CancellationToken.None).WaitAsync(HangGuard);

        await rt.SendSpecialKeyAsync("Escape").WaitAsync(HangGuard);

        await Assert.That(spawns.Seen[0].Process.TerminateCalls).IsEqualTo(0);
        await Assert.That(rt.HasExited).IsFalse();
        await Assert.That(spawns.Count).IsEqualTo(1);
    }
}
