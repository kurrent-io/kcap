using System.Threading.Channels;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>An MCP server's input fed one line at a time, so a test can answer what the server wrote.</summary>
sealed class McpLoopInput : TextReader {
    readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

    public void Add(string line) => _lines.Writer.TryWrite(line);

    public void End() => _lines.Writer.TryComplete();

    public override async Task<string?> ReadLineAsync() =>
        await _lines.Reader.WaitToReadAsync() && _lines.Reader.TryRead(out var line) ? line : null;
}
