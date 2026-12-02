using System.Text.Json;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.WakeUps;

/// The HTTP channel. <paramref name="http"/> must already carry the caller's bearer. Degrades rather
/// than throws, except for the caller's own cancellation, which propagates.
public sealed class SessionWakeUpsClient(HttpClient http, string serverUrl) {
    readonly string _base = serverUrl.TrimEnd('/');

    public async Task<SessionWakeUpsRead> ReadAsync(string sessionId, CancellationToken ct) {
        try {
            using var req  = new HttpRequestMessage(HttpMethod.Get, $"{_base}/api/wakeups?session_id={Uri.EscapeDataString(sessionId)}");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;

            if (status == 401) return SessionWakeUpsRead.Of(SessionWakeUpsReadKind.SignedOut);

            if (status is >= 200 and < 300)
                // System.Text.Json fills a null list and null elements despite their non-nullable types.
                return await ParseAsync(resp, ct).ConfigureAwait(false) is { WakeUps: { } wakeUps } && wakeUps.All(w => w is not null)
                    ? new(SessionWakeUpsReadKind.Ready, wakeUps)
                    : SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable);

            if (status is >= 400 and < 500) {
                var coded = await HasErrorCodeAsync(resp, ct).ConfigureAwait(false);
                // With the feature off nothing is mapped under the route: the fallback answers with no refusal code.
                if (!coded && status is 404 or 405) return SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unsupported);
                if (coded) return SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Refused);
            }

            return SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable);
        } catch (Exception e) when (HttpReadFailures.IsTransient(e, ct)) {
            return SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable);
        }
    }

    static async Task<ListWakeUpsDto?> ParseAsync(HttpResponseMessage resp, CancellationToken ct) {
        try {
            return await resp.Content.ReadFromJsonAsync(CapacitorJsonContext.Default.ListWakeUpsDto, ct).ConfigureAwait(false);
        } catch (JsonException) {
            return null;
        }
    }

    static async Task<bool> HasErrorCodeAsync(HttpResponseMessage resp, CancellationToken ct) {
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)) return false;

        try {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.Str("error") is { Length: > 0 };
        } catch (JsonException) {
            return false;
        }
    }
}
