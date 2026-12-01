using System.Text.Json;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>The Antigravity app engine's local Connect API: unary calls and server-streaming calls.</summary>
internal interface ILanguageServerClient {
    Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct);

    IAsyncEnumerable<JsonElement> StreamAsync(string method, JsonElement body, CancellationToken ct);
}
