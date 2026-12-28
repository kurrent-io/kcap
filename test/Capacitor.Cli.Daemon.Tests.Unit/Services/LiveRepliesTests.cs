using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A watcher sees the message being written, from the text so far, and never holds up the writer.</summary>
public class LiveRepliesTests {
    static AcpEventEnvelope Piece(string itemId, string text) =>
        new(Kind: AcpEventKind.AssistantText, Text: text, Ephemeral: true, ItemId: itemId);

    [Test]
    public async Task A_watch_opened_mid_reply_starts_from_the_text_so_far() {
        var replies = new LiveReplies();
        replies.Observe(Piece("m1", "It has"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var watch = replies.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        await Assert.That(await watch.MoveNextAsync()).IsTrue();
        await Assert.That(watch.Current).IsEqualTo(new LiveReply("m1", "It has"));

        replies.Observe(Piece("m1", "It has three parts"));
        await Assert.That(await watch.MoveNextAsync()).IsTrue();
        await Assert.That(watch.Current).IsEqualTo(new LiveReply("m1", "It has three parts"));
    }

    [Test]
    public async Task A_watcher_that_falls_behind_gets_the_newest_piece_and_never_blocks_the_writer() {
        var replies = new LiveReplies();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var watch = replies.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var first = watch.MoveNextAsync().AsTask();
        replies.Observe(Piece("m1", "a"));
        await Assert.That(await first).IsTrue();

        for (var i = 0; i < 1000; i++) replies.Observe(Piece("m1", new string('a', i + 2)));

        await Assert.That(await watch.MoveNextAsync()).IsTrue();
        await Assert.That(watch.Current.Text.Length).IsEqualTo(1001);
    }
}
