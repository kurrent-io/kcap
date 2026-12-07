using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

internal sealed class LanguageServerClient(HttpClient http, int port, string csrf) : ILanguageServerClient {
    const string CsrfHeader  = "x-codeium-csrf-token";
    const byte   EndOfStream = 0x02;

    public async Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct) {
        using var request = Build(method, "application/json", Encoding.UTF8.GetBytes(body.GetRawText()));
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode) throw new LanguageServerRpcException(method, (int)response.StatusCode, text);

        using var doc = JsonDocument.Parse(text);

        return doc.RootElement.Clone();
    }

    public async IAsyncEnumerable<JsonElement> StreamAsync(
            string                                     method,
            JsonElement                                body,
            [EnumeratorCancellation] CancellationToken ct
        ) {
        var json    = Encoding.UTF8.GetBytes(body.GetRawText());
        var payload = new byte[5 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1, 4), json.Length);
        json.CopyTo(payload, 5);

        using var request  = Build(method, "application/connect+json", payload);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!response.IsSuccessStatusCode)
            throw new LanguageServerRpcException(method, (int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var header = new byte[5];

        while (await ReadHeaderAsync(stream, header, ct)) {
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));

            if (length < 0) throw new LanguageServerRpcException(method, (int)response.StatusCode, "Invalid envelope length");

            var frame = new byte[length];
            await stream.ReadExactlyAsync(frame, ct);

            using var doc = length == 0 ? JsonDocument.Parse("{}") : JsonDocument.Parse(frame);

            if ((header[0] & EndOfStream) == 0) {
                yield return doc.RootElement.Clone();

                continue;
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error))
                throw new LanguageServerRpcException(method, (int)response.StatusCode, error.GetRawText());

            yield break;
        }
    }

    /// <summary>False only on a clean end between envelopes; a stream cut mid-header throws.</summary>
    static async Task<bool> ReadHeaderAsync(Stream stream, byte[] header, CancellationToken ct) {
        var read = await stream.ReadAsync(header.AsMemory(0, 1), ct);

        if (read == 0) return false;

        await stream.ReadExactlyAsync(header.AsMemory(1, 4), ct);

        return true;
    }

    HttpRequestMessage Build(string method, string contentType, byte[] body) {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"http://127.0.0.1:{port}/exa.language_server_pb.LanguageServerService/{method}"
        ) { Content = content };
        request.Headers.Add(CsrfHeader, csrf);

        return request;
    }
}
