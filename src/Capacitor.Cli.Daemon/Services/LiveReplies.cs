using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>The message an agent is writing, for the local chats watching it. Fed redacted envelopes by
/// <see cref="TranscriptRedactionStage"/>, which never waits on a watcher: each holds only the newest piece, and
/// a piece is the whole text so far, so one a watcher never read is lost for nothing.</summary>
internal sealed class LiveReplies {
    readonly Lock _lock = new();
    readonly List<Channel<LiveReply>> _watchers = [];
    LiveReply? _current;
    bool _completed;

    /// <summary>Takes every redacted envelope, a subagent's ignored. A piece of a message becomes the reply so far;
    /// the message's finished envelope retires it, so a watcher arriving later is not handed text that is done.</summary>
    public void Observe(AcpEventEnvelope envelope) {
        if (envelope is not { Kind: AcpEventKind.AssistantText, AgentId: null, ItemId: { } itemId }) return;

        lock (_lock) {
            if (!envelope.Ephemeral) {
                if (_current?.ItemId == itemId) _current = null;
                return;
            }
            _current = new LiveReply(itemId, WithoutUnfinishedSecret(envelope.Text ?? ""));
            foreach (var watcher in _watchers) watcher.Writer.TryWrite(_current);
        }
    }

    /// <summary>The redactor recognizes a secret only once enough of it is written, so the word still being written
    /// is held back, and a PEM block from its first line until its last one is complete.</summary>
    static string WithoutUnfinishedSecret(string text) {
        const string begin = "-----BEGIN", end = "-----END", dashes = "-----";

        for (var from = 0; text.IndexOf(begin, from, StringComparison.Ordinal) is >= 0 and var block;) {
            var footer = text.IndexOf(end, block, StringComparison.Ordinal);
            var closed = footer < 0 ? -1 : text.IndexOf(dashes, footer + end.Length, StringComparison.Ordinal);
            if (closed < 0) return text[..block];
            from = closed + dashes.Length;
        }

        // Chinese and Japanese put no spaces between words, so waiting for one would hold back a whole paragraph.
        var length = text.Length;
        while (length > 0 && !char.IsWhiteSpace(text[length - 1]) && char.GetUnicodeCategory(text[length - 1]) != UnicodeCategory.OtherLetter) length--;
        return text[..length];
    }

    /// <summary>The reply so far at once, if one is being written, then each newer piece, until
    /// <see cref="Complete"/> or <paramref name="ct"/>.</summary>
    public async IAsyncEnumerable<LiveReply> WatchAsync([EnumeratorCancellation] CancellationToken ct) {
        var channel = Channel.CreateBounded<LiveReply>(new BoundedChannelOptions(1) {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_lock) {
            if (_completed) channel.Writer.TryComplete();
            else {
                if (_current is { } current) channel.Writer.TryWrite(current);
                _watchers.Add(channel);
            }
        }

        try {
            await foreach (var reply in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return reply;
        } finally {
            lock (_lock) _watchers.Remove(channel);
        }
    }

    /// <summary>Ends every watch, and any started after: the runtime writes no more.</summary>
    public void Complete() {
        lock (_lock) {
            _completed = true;
            _current = null;
            foreach (var watcher in _watchers) watcher.Writer.TryComplete();
        }
    }
}
