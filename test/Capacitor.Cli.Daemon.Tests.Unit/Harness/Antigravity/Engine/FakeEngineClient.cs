using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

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

        return Handler is { } handler ? handler(method, body, ct) : Default(method);
    }

    public int CallCount(string method) {
        lock (Log) return Log.Count(m => m == method);
    }

    public static Task<JsonElement> Default(string method) =>
        Task.FromResult(method == "GetCascadeTrajectory"
            ? EngineFrames.Json("""{"trajectory":{"trajectoryId":"traj-1"}}""")
            : EngineFrames.Json("{}"));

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
