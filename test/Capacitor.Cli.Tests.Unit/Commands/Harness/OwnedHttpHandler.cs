using System.Collections.Concurrent;

namespace Capacitor.Cli.Tests.Unit.Commands.Harness;

/// <summary>Sends over the real network on behalf of one test, and records what it sent. A stub server cannot tell whose
/// request it took: a hook leaves its memory fetch running when it returns, and one sent after its test ended reaches
/// whichever server has the port by then. Disposing this stops such a fetch before it is sent.</summary>
sealed class OwnedHttpHandler() : DelegatingHandler(new SocketsHttpHandler()) {
    readonly CancellationTokenSource                   _ended = new();
    readonly ConcurrentQueue<(string Method, Uri Uri)> _sent = new();

    public IReadOnlyList<(string Method, Uri Uri)> Sent => [.. _sent];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        _ended.Token.ThrowIfCancellationRequested();
        _sent.Enqueue((request.Method.Method, request.RequestUri!));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _ended.Token);
        return await base.SendAsync(request, linked.Token);
    }

    protected override void Dispose(bool disposing) {
        // Left undisposed: a late send still reads its token.
        if (disposing) _ended.Cancel();
        base.Dispose(disposing);
    }
}
