using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>The message an agent is writing, for the local chats watching it and nothing else: the journal and the
/// server take only finished messages. The runtime never waits on a watcher: each holds only the newest piece, and a
/// piece is the whole text so far, so one a watcher never read is lost for nothing.</summary>
internal sealed class LiveReplies {
    readonly Lock _lock = new();
    readonly List<Channel<LiveReply>> _watchers = [];
    readonly StringBuilder _text = new();
    string? _itemId;
    bool _completed;

    /// <summary>Adds what the agent just wrote of a message. Another message's text starts over.</summary>
    public void Append(string itemId, string delta) {
        lock (_lock) {
            if (_itemId != itemId) {
                _itemId = itemId;
                _text.Clear();
            }

            _text.Append(delta);
            if (_watchers.Count == 0) return;

            var piece = new LiveReply(itemId, _text.ToString());
            foreach (var watcher in _watchers) watcher.Writer.TryWrite(piece);
        }
    }

    /// <summary>Retires a finished message, so a watcher arriving later is not handed text that is done.</summary>
    public void Finish(string itemId) {
        lock (_lock) {
            if (_itemId == itemId) _itemId = null;
        }
    }

    /// <summary>The reply so far at once, if one is being written, then each newer piece, redacted, until
    /// <see cref="Complete"/> or <paramref name="ct"/>.</summary>
    public async IAsyncEnumerable<LiveReply> WatchAsync([EnumeratorCancellation] CancellationToken ct) {
        var channel = Channel.CreateBounded<LiveReply>(new BoundedChannelOptions(1) {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_lock) {
            if (_completed) channel.Writer.TryComplete();
            else {
                if (_itemId is { } itemId) channel.Writer.TryWrite(new LiveReply(itemId, _text.ToString()));
                _watchers.Add(channel);
            }
        }

        try {
            await foreach (var piece in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                if (Redacted(piece) is { } reply) yield return reply;
        } finally {
            lock (_lock) _watchers.Remove(channel);
        }
    }

    /// <summary>Ends every watch, and any started after: the runtime writes no more.</summary>
    public void Complete() {
        lock (_lock) {
            _completed = true;
            foreach (var watcher in _watchers) watcher.Writer.TryComplete();
        }
    }

    /// <summary>Null when nothing can be shown yet, or redaction failed: a later piece carries the same text.</summary>
    static LiveReply? Redacted(LiveReply piece) {
        var text = WithoutUnfinishedSecret(piece.Text);
        if (text.Length == 0) return null;

        try {
            var budget = new RedactionBudget(TimeProvider.System);
            return piece with { Text = SecretRedactor.WatcherPatterns.Redact(text, keyIsSecret: false, budget) ?? text };
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>The redactor recognizes a secret only once enough of it is written, so a piece loses the word still
    /// being written, and a PEM block from its first line until the end line with the same label. Cut before redaction: a
    /// key's name in front of the block has the redactor mask the block's opening and leave its body.</summary>
    static string WithoutUnfinishedSecret(string text) {
        const string begin = "-----BEGIN", dashes = "-----";

        // The word goes first: taking it off a block's last line afterwards would leave the block open again.
        text = text[..WordStart(text, text.Length)];

        for (var from = 0; text.IndexOf(begin, from, StringComparison.Ordinal) is >= 0 and var block;) {
            var label    = block + begin.Length;
            var labelEnd = text.IndexOf(dashes, label, StringComparison.Ordinal);
            var footer   = labelEnd < 0 ? null : $"-----END{text[label..labelEnd]}-----";
            var end      = footer is null ? -1 : text.IndexOf(footer, labelEnd, StringComparison.Ordinal);
            if (footer is null || end < 0) return text[..WordStart(text, block)];
            from = end + footer.Length;
        }

        return text;
    }

    static int WordStart(string text, int end) {
        while (end > 0 && !char.IsWhiteSpace(text[end - 1])) end--;
        return end;
    }
}
