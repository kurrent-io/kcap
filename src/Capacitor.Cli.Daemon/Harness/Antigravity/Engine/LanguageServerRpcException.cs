namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>An engine call the engine refused: a non-200 answer, or a stream that ended in an error frame.</summary>
internal sealed class LanguageServerRpcException(string method, int status, string body)
    : Exception($"Engine call {method} failed with status {status}") {
    const int BodyCap = 2048;

    public string Method { get; } = method;
    public int    Status { get; } = status;
    public string Body   { get; } = body.Length <= BodyCap ? body : body[..BodyCap];
}
