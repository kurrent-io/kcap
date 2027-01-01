using System.Threading.Channels;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// A lossy runtime's transcript channel: when it is full the oldest envelope gives way. Each one that
/// does is counted, because it never reaches the redaction stage and the journal can only note it as a gap.
/// </summary>
internal sealed class TranscriptChannel {
    readonly Channel<AcpEventEnvelope> _channel;
    int                                _dropped;

    public TranscriptChannel(int capacity) =>
        _channel = Channel.CreateBounded<AcpEventEnvelope>(
            new BoundedChannelOptions(capacity) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest },
            itemDropped: _ => Interlocked.Increment(ref _dropped));

    public ChannelReader<AcpEventEnvelope> Reader => _channel.Reader;
    public ChannelWriter<AcpEventEnvelope> Writer => _channel.Writer;

    public int Dropped => Volatile.Read(ref _dropped);
}
