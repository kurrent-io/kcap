using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// Newline-delimited JSON over <c>claude --input-format stream-json --output-format stream-json</c>,
/// the wire the Claude Agent SDK speaks. Owns framing, control-request correlation, and answers to
/// <c>can_use_tool</c>. Every other frame goes to <see cref="OnMessage"/> unchanged.
/// </summary>
/// <remarks>
/// A permission answer can wait on a person, so each one runs off the read loop; the loop keeps reading
/// and a second request is never queued behind the first. A line that does not parse is logged and
/// skipped, because ending the loop would strand every pending request.
/// </remarks>
internal sealed class ClaudeStreamJsonConnection : IAsyncDisposable {
    readonly Stream _stdin;
    readonly Stream _stdout;
    readonly ILogger _logger;
    readonly SemaphoreSlim _writeGate = new(1, 1);
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new();
    readonly ConcurrentDictionary<Task, byte> _answering = new();
    long _nextRequest;

    public ClaudeStreamJsonConnection(Stream stdin, Stream stdout, ILogger logger) {
        _stdin  = stdin;
        _stdout = stdout;
        _logger = logger;
    }

    /// <summary>Every frame that is not a control frame, in arrival order.</summary>
    public Action<JsonNode>? OnMessage { get; set; }

    /// <summary>Decides a <c>can_use_tool</c> request. Unset, every request is denied.</summary>
    public Func<ClaudeToolPermissionRequest, CancellationToken, Task<ClaudeToolPermissionDecision>>? OnCanUseTool { get; set; }

    /// <summary>Sends a control request and waits for the response that carries its id. A response
    /// whose subtype is <c>error</c> throws.</summary>
    public async Task<JsonNode?> RequestAsync(JsonObject request, CancellationToken ct) {
        var id = Interlocked.Increment(ref _nextRequest).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        using var registration = ct.Register(() => waiter.TrySetCanceled(ct));
        try {
            await WriteAsync(new JsonObject {
                ["type"]       = "control_request",
                ["request_id"] = id,
                ["request"]    = request,
            }, ct);
            return await waiter.Task;
        } finally {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends one user turn. Claude runs it as the next prompt.</summary>
    public Task SendUserTurnAsync(string text, CancellationToken ct) =>
        WriteAsync(new JsonObject {
            ["type"]               = "user",
            ["session_id"]         = "",
            ["message"]            = new JsonObject {
                ["role"]    = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            },
            ["parent_tool_use_id"] = null,
        }, ct);

    /// <summary>Reads frames until the stream ends. Pending requests then fail: nothing can answer them.</summary>
    public async Task RunAsync(CancellationToken ct) {
        using var reader = new StreamReader(_stdout, Encoding.UTF8, leaveOpen: true);
        try {
            while (await reader.ReadLineAsync(ct) is { } line) {
                if (line.Length == 0) continue;

                JsonNode? frame;
                try {
                    frame = JsonNode.Parse(line);
                } catch (JsonException ex) {
                    _logger.LogWarning(ex, "claude stream-json: skipped a line that is not JSON");
                    continue;
                }
                if (frame is not JsonObject obj) continue;

                switch (obj["type"]?.GetValue<string>()) {
                    case "control_response":
                        Complete(obj);
                        break;
                    case "control_request":
                        Track(AnswerAsync(obj, ct));
                        break;
                    default:
                        OnMessage?.Invoke(obj);
                        break;
                }
            }
        } finally {
            foreach (var waiter in _pending.Values) waiter.TrySetException(new IOException("claude stream-json ended before answering"));
        }
    }

    /// <summary>Closes the input so the CLI sees end of input and finishes its last turn.</summary>
    public async Task CloseInputAsync() {
        await _writeGate.WaitAsync();
        try {
            await _stdin.FlushAsync();
            await _stdin.DisposeAsync();
        } finally {
            _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync() {
        await Task.WhenAll(_answering.Keys);
        _writeGate.Dispose();
    }

    void Complete(JsonObject frame) {
        var response = frame["response"] as JsonObject;
        var id = response?["request_id"]?.GetValue<string>();
        if (id is null || !_pending.TryRemove(id, out var waiter)) return;

        if (response!["subtype"]?.GetValue<string>() == "error") {
            waiter.TrySetException(new InvalidOperationException(response["error"]?.GetValue<string>() ?? "control request failed"));
            return;
        }
        waiter.TrySetResult(response["response"]);
    }

    async Task AnswerAsync(JsonObject frame, CancellationToken ct) {
        var id = frame["request_id"]?.GetValue<string>() ?? "";
        var request = frame["request"] as JsonObject;
        var subtype = request?["subtype"]?.GetValue<string>();

        JsonObject response;
        if (subtype == "can_use_tool") {
            response = await DecideAsync(id, request!, ct);
        } else {
            _logger.LogWarning("claude stream-json: unsupported control request {Subtype}", subtype);
            response = new JsonObject {
                ["subtype"]    = "error",
                ["request_id"] = id,
                ["error"]      = $"unsupported control request: {subtype}",
            };
        }
        await WriteAsync(new JsonObject { ["type"] = "control_response", ["response"] = response }, ct);
    }

    async Task<JsonObject> DecideAsync(string id, JsonObject request, CancellationToken ct) {
        var input = request["input"]?.DeepClone();
        var decision = OnCanUseTool is null
            ? ClaudeToolPermissionDecision.Deny("no permission handler is attached")
            : await OnCanUseTool(new ClaudeToolPermissionRequest(
                request["tool_name"]?.GetValue<string>() ?? "",
                input,
                request["tool_use_id"]?.GetValue<string>()), ct);

        var body = decision.Allowed
            ? new JsonObject { ["behavior"] = "allow", ["updatedInput"] = decision.UpdatedInput?.DeepClone() ?? input?.DeepClone() }
            : new JsonObject { ["behavior"] = "deny", ["message"] = decision.Message ?? "denied" };

        return new JsonObject { ["subtype"] = "success", ["request_id"] = id, ["response"] = body };
    }

    void Track(Task answer) {
        _answering[answer] = 0;
        _ = answer.ContinueWith(t => {
            _answering.TryRemove(answer, out _);
            if (t.IsFaulted) _logger.LogWarning(t.Exception, "claude stream-json: failed to answer a control request");
        }, TaskScheduler.Default);
    }

    async Task WriteAsync(JsonObject frame, CancellationToken ct) {
        var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString() + "\n");
        await _writeGate.WaitAsync(ct);
        try {
            await _stdin.WriteAsync(bytes, ct);
            await _stdin.FlushAsync(ct);
        } finally {
            _writeGate.Release();
        }
    }
}
