using System.Threading.Channels;
using Capacitor.Cli.Core;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// The bounded forward buffer that decouples the codex app-server stdout reader from SignalR
/// envelope forwarding. Envelopes are emitted synchronously from the single notification-handling path
/// (the app-server read loop); the SignalR forwarder drains <see cref="Reader"/> independently.
///
/// <para>Overflow policy:</para>
/// <list type="bullet">
/// <item><description><b>Envelopes are NEVER dropped.</b> When the buffer is full an
/// emit BLOCKS the caller — the read loop stops consuming stdout and the app-server blocks on its
/// writes, which is lossless (a slow reader loses nothing; the app-server buffers/blocks). A gap in the
/// stream would corrupt the transcript permanently; a stall does not.</description></item>
/// <item><description><b>Stall watchdog.</b> If an emit stays blocked past
/// <c>forwardStallSeconds</c>, the buffer fires <c>onStall</c> ONCE (a deterministic terminal fault) and
/// stops accepting — never an indefinite wedge, and never a silently incomplete transcript
/// (the fault makes the truncation loud).</description></item>
/// </list>
/// Not thread-safe for concurrent emit (single writer = the read loop); the reader side is a standard
/// channel reader consumed by one forwarder.
/// </summary>
internal sealed class CodexForwardBuffer : IDisposable {
    readonly Channel<AcpEventEnvelope> _channel;
    readonly TimeSpan          _stallTimeout;
    readonly TimeProvider      _time;
    readonly CancellationToken _shutdown;
    readonly Action<TimeSpan>  _onStall;
    readonly ILogger?          _logger;
    int _stalled;

    public CodexForwardBuffer(
            int capacity, TimeSpan stallTimeout, TimeProvider time, CancellationToken shutdown,
            Action<TimeSpan> onStall, ILogger? logger = null) {
        _channel = Channel.CreateBounded<AcpEventEnvelope>(new BoundedChannelOptions(capacity) {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        _stallTimeout = stallTimeout;
        _time         = time;
        _shutdown     = shutdown;
        _onStall      = onStall;
        _logger       = logger;
    }

    /// <summary>The forwarder's drain side — FIFO, real seq assigned downstream (envelopes carry the
    /// placeholder <c>Seq=0</c>).</summary>
    public ChannelReader<AcpEventEnvelope> Reader => _channel.Reader;

    /// <summary>True once the stall watchdog has fired; further emits are no-ops (the agent is being
    /// faulted and its tail is deliberately truncated, loudly, by <c>onStall</c>).</summary>
    public bool Stalled => Volatile.Read(ref _stalled) == 1;

    /// <summary>Emit one envelope from the read loop. Blocks when full (backpressure). A no-op once stalled.</summary>
    public void Emit(AcpEventEnvelope env) {
        if (Stalled) return;

        // The fast path when there is room.
        if (!_channel.Writer.TryWrite(env)) WriteBlocking(env);
    }

    void WriteBlocking(AcpEventEnvelope env) {
        using var cap   = new CancellationTokenSource(_stallTimeout, _time);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(_shutdown, cap.Token);
        try {
            // Blocks the read-loop thread until space frees — the app-server blocks on stdout (lossless).
            _channel.Writer.WriteAsync(env, stall.Token).AsTask().GetAwaiter().GetResult();
        } catch (ChannelClosedException) {
            // The ordinary teardown race: Complete() ran while this write was blocked (or arrived
            // after). Debug, not Warning — every clean stop can hit this.
            _logger?.LogDebug(
                "Codex: dropped a transcript envelope (Kind={Kind}) — forward buffer already completed.",
                env.Kind);
        } catch (OperationCanceledException) {
            // Shutdown fired mid-wait: we are tearing down, so drop this envelope silently (the session
            // is ending anyway) rather than propagating out of the read-loop notification handler.
            if (_shutdown.IsCancellationRequested) return;
            // Otherwise the buffer stayed full past the stall timeout → deterministic terminal fault. The
            // undrained tail is lost by design and reported loudly by onStall (never silently).
            if (Interlocked.Exchange(ref _stalled, 1) == 0) _onStall(_stallTimeout);
        }
    }

    /// <summary>Signals the reader no more envelopes will arrive (session ended / teardown).</summary>
    public void Complete() => _channel.Writer.TryComplete();

    public void Dispose() => _channel.Writer.TryComplete();
}
