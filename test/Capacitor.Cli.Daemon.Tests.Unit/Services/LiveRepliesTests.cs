using System.Text.Json.Nodes;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A reply's whole way through the daemon: Codex's app-server writes it, and the desktop's client reads it
/// off the control socket.</summary>
public class LiveRepliesTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempHome]       public required TempHome       Home   { get; init; }
    [TempDir]        public required TempDir        Tmp    { get; init; }

    [Test]
    public async Task A_reply_reaches_the_desktop_while_codex_writes_it_and_never_shows_a_secret() {
        await using var codex = new FakeCodexAppServer();
        using var journal = TranscriptJournal.ForAgent(Tmp.Path, "a1", NullLogger.Instance, TimeProvider.System);
        journal.Open("/repo", null);

        await new OrchestratorFixture(Config, Home, "live-reply").ServeAsync(async (daemon, ct) => {
            var (runtime, _, _) = CodexAppServerHostedAgentRuntimeTests.Build(
                _ => codex, CodexAppServerHostedAgentRuntimeTests.Launch(), emitEnvelopes: true);
            AgentOrchestratorHarness.SeedAcpAgent(daemon.Orchestrator, "a1", runtime, journal: journal);
            await runtime.StartAsync(ct);

            var desktop = new LocalControlOps(daemon.Config.Store, daemon.Config.Name, TimeProvider.System);
            await using var shown = desktop.WatchReplyAsync("a1", ct).GetAsyncEnumerator(ct);

            async Task<string> ShownAfterCodexWrites(string delta) {
                await codex.SendNotificationAsync("item/agentMessage/delta", new JsonObject {
                    ["threadId"] = codex.ThreadId, ["turnId"] = "t1", ["itemId"] = "m1", ["delta"] = delta,
                });
                await Assert.That(await shown.MoveNextAsync()).IsTrue();
                return shown.Current.Text;
            }

            await Assert.That(await ShownAfterCodexWrites("Push with ghp_0123")).IsEqualTo("Push with ");
            await Assert.That(await ShownAfterCodexWrites("456789abcdefghij or ")).IsEqualTo("Push with [REDACTED] or ");
            await Assert.That(await ShownAfterCodexWrites("this:\nPRIVATE_KEY=-----BEGIN RSA PRIVATE KEY-----\nMIIE\n")).IsEqualTo("Push with [REDACTED] or this:\n");
            await Assert.That(await ShownAfterCodexWrites("-----END RSA PRIVATE KEY-----")).IsEqualTo("Push with [REDACTED] or this:\n");
            await Assert.That(await ShownAfterCodexWrites("\n")).IsEqualTo("Push with [REDACTED] or this:\nPRIVATE_KEY=[REDACTED]\n");
        });
    }

    /// <summary>The redactor masks a key only between matching lines, so another block's end line must not release it.</summary>
    [Test]
    public async Task A_private_key_stays_hidden_behind_another_blocks_end_line() {
        var replies = new LiveReplies();
        replies.Append("m1", "Key:\n-----BEGIN RSA PRIVATE KEY-----\nMIIE\n-----END CERTIFICATE-----\n");

        await using var shown = replies.WatchAsync(CancellationToken.None).GetAsyncEnumerator();

        await Assert.That(await shown.MoveNextAsync()).IsTrue();
        await Assert.That(shown.Current.Text).IsEqualTo("Key:\n");
    }

    [Test]
    public async Task A_chat_opened_after_a_reply_finished_is_not_shown_it_as_live() {
        var replies = new LiveReplies();
        replies.Append("m1", "All done. ");
        replies.Finish("m1");

        await using var shown = replies.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var next = shown.MoveNextAsync();
        replies.Complete();

        await Assert.That(await next).IsFalse();
    }
}
