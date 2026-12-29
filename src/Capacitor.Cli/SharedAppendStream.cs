using Microsoft.Win32.SafeHandles;

namespace Capacitor.Cli;

/// <summary>Appends to a file others may be appending to. <see cref="FileMode.Append"/> finds the end only once, at the
/// open, so two writers would overwrite each other.</summary>
sealed class SharedAppendStream(string path) : Stream {
    readonly SafeFileHandle _file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    public override bool CanRead  => false;
    public override bool CanSeek  => false;
    public override bool CanWrite => true;
    public override long Length   => RandomAccess.GetLength(_file);

    public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(ReadOnlySpan<byte> buffer) => RandomAccess.Write(_file, buffer, RandomAccess.GetLength(_file));

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Flush() { }

    public override int  Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin)       => throw new NotSupportedException();
    public override void SetLength(long value)                      => throw new NotSupportedException();

    protected override void Dispose(bool disposing) {
        if (disposing) _file.Dispose();
        base.Dispose(disposing);
    }
}
