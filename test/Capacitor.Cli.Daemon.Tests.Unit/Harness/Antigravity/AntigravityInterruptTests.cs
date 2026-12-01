using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using static Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.AntigravityRuntimeFakes;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

public class AntigravityInterruptTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    sealed class Spawns(params FakeTurn[] turns) {
        public readonly List<(FakeAgyTurnProcess Process, string? ConversationId)> Seen = [];

        public Task<IAgyTurnProcess> Spawn(string prompt, string? conversationId, CancellationToken ct) {
            lock (Seen) {
                var process = new FakeAgyTurnProcess(turns[Math.Min(Seen.Count, turns.Length - 1)], FixedConversationId);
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
