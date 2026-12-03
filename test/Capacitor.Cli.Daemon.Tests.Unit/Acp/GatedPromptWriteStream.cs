using System.Text;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

/// <summary>Wraps a connection's write stream and holds the first <c>session/prompt</c> frame's write until
/// <see cref="Release"/>, so a test can act while that prompt is mid-write.</summary>
sealed class GatedPromptWriteStream(Stream inner) : Stream {
    readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _gated;

    /// <summary>Completes once the prompt's write is being held.</summary>
    public Task PromptBlocked => _blocked.Task;

    public void Release() => _release.TrySetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
        if (Encoding.UTF8.GetString(buffer.Span).Contains("\"session/prompt\"", StringComparison.Ordinal)
         && Interlocked.Exchange(ref _gated, 1) == 0) {
            _blocked.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }

        await inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override void Flush() => inner.Flush();

    public override bool CanRead  => false;
    public override bool CanSeek  => false;
    public override bool CanWrite => true;
    public override long Length   => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int  Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing) {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
