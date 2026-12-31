using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>Collects each line an MCP server writes as one response, safe to read while it writes.</summary>
sealed class McpLoopOutput : TextWriter {
    readonly ConcurrentQueue<JsonObject> _lines = new();
    readonly SemaphoreSlim _written = new(0);

    public override Encoding Encoding => Encoding.UTF8;

    public override Task WriteLineAsync(string? value) {
        _lines.Enqueue(JsonNode.Parse(value!)!.AsObject());
        _written.Release();
        return Task.CompletedTask;
    }

    public IReadOnlyList<JsonObject> All => [.. _lines];

    public IEnumerable<string> Ids => _lines.Select(l => l["id"]!.ToJsonString());

    public JsonObject To(int id) => _lines.Single(l => l["id"]!.ToJsonString() == id.ToString());

    public async Task WaitForAsync(int count) {
        while (_lines.Count < count) {
            if (!await _written.WaitAsync(TimeSpan.FromSeconds(10)))
                throw new TimeoutException($"Expected {count} responses, saw {_lines.Count}.");
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing) _written.Dispose();
        base.Dispose(disposing);
    }
}
