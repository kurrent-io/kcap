using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

/// <summary>An engine process whose liveness the test sets; every termination is appended to <see cref="Log"/>.</summary>
internal sealed class FakeEngineProcess(List<string>? log = null) : ILanguageServerProcess {
    public List<string> Log { get; } = log ?? [];

    public int  Pid          => 4242;
    public bool HasExited    { get; set; }
    public int? ExitCode     { get; set; }
    public int  Terminations { get; private set; }

    public string LogTail(int maxBytes) => "";

    public Task TerminateAsync(TimeSpan? timeout = null) {
        lock (Log) Log.Add("terminate");
        Terminations++;
        HasExited = true;
        ExitCode ??= 137;

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// An engine API whose unary calls are recorded and answered by <see cref="Handler"/>, and whose every
/// <c>StreamAsync</c> subscription is handed to the test as a writer: frames written to it are what the
/// subscriber reads, completing it ends the stream, and completing it with an exception drops it.
/// </summary>
internal sealed class FakeEngineClient(List<string>? log = null) : ILanguageServerClient {
    readonly Channel<(string Method, JsonElement Body)> _calls         = Channel.CreateUnbounded<(string, JsonElement)>();
    readonly Channel<ChannelWriter<JsonElement>>       _subscriptions = Channel.CreateUnbounded<ChannelWriter<JsonElement>>();
    int _subscriptionCount;

    public List<string> Log { get; } = log ?? [];

    public Func<string, JsonElement, CancellationToken, Task<JsonElement>>? Handler { get; set; }

    public int SubscriptionCount => Volatile.Read(ref _subscriptionCount);

    public JsonElement? LastSubscribeBody { get; private set; }

    public Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct) {
        lock (Log) Log.Add(method);
        _calls.Writer.TryWrite((method, body));

        if (Handler is { } handler) return handler(method, body, ct);

        return Task.FromResult(method == "GetCascadeTrajectory"
            ? EngineFrames.Json("""{"trajectory":{"trajectoryId":"traj-1"}}""")
            : EngineFrames.Json("{}"));
    }

    public async IAsyncEnumerable<JsonElement> StreamAsync(
            string method,
            JsonElement body,
            [EnumeratorCancellation] CancellationToken ct
        ) {
        var stream = Channel.CreateUnbounded<JsonElement>();
        LastSubscribeBody = body;
        Interlocked.Increment(ref _subscriptionCount);
        _subscriptions.Writer.TryWrite(stream.Writer);

        await foreach (var frame in stream.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return frame;
    }

    public async Task<ChannelWriter<JsonElement>> NextSubscription() {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        return await _subscriptions.Reader.ReadAsync(guard.Token);
    }

    public async Task<JsonElement> NextCall(string method) {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (true) {
            var (name, body) = await _calls.Reader.ReadAsync(guard.Token);
            if (name == method) return body;
        }
    }
}

/// <summary><c>StreamAgentStateUpdates</c> frames in the engine's wire shape, each wrapped in <c>{"update": …}</c>.</summary>
internal static class EngineFrames {
    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static JsonElement Status(string status) =>
        Json($$$"""{"update":{"status":"CASCADE_RUN_STATUS_{{{status}}}"}}""");

    public static JsonElement Planner(uint index, string text, string status = "RUNNING") =>
        Steps(status, index, $$$"""{"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"response":"{{{text}}}"}}""");

    public static JsonElement Waiting(uint index, string action, string target) =>
        Steps("RUNNING", index,
            """{"type":"CORTEX_STEP_TYPE_GENERIC","status":"CORTEX_STEP_STATUS_WAITING","requestedInteraction":{"permission":{"resource":"""
          + $$"""{"action":"{{action}}","target":"{{target}}"}""" + "}}}");

    public static JsonElement Canceled(uint index) =>
        Steps("RUNNING", index, """{"type":"CORTEX_STEP_TYPE_GENERIC","status":"CORTEX_STEP_STATUS_CANCELED"}""");

    static JsonElement Steps(string status, uint index, string step) =>
        Json($$$"""{"update":{"status":"CASCADE_RUN_STATUS_{{{status}}}","mainTrajectoryUpdate":{"stepsUpdate":{"indices":[{{{index}}}],"steps":[{{{step}}}]"""
          + "}}}}");
}
