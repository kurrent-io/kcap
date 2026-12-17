using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Commands;

/// <summary>The server calls the routed import sources share: the transcript watermark probe and the synthetic hook posts.</summary>
internal sealed class RoutedImportClient(HttpClient http, TimeProvider time, string baseUrl) {
    /// <summary>The highest line the server holds for the session, or for one agent's stream within it; null when it holds none.</summary>
    /// <exception cref="SessionDeletedException">The server deleted the session.</exception>
    /// <exception cref="HttpRequestException">Any other unsuccessful status, carried on the exception.</exception>
    public async Task<int?> FetchServerLastLineAsync(string sessionId, CancellationToken ct, string? agentId = null) =>
        await FetchServerWatermarkAsync(sessionId, ct, agentId) is { } line and >= 0 ? line : null;

    /// <summary>As <see cref="FetchServerLastLineAsync"/>, except that a stream the server holds without a line answers
    /// <see cref="TranscriptImportLedger.NoLines"/>, and null is one it does not know, which is also how it answers a
    /// read that failed.</summary>
    /// <exception cref="SessionDeletedException">The server deleted the session.</exception>
    /// <exception cref="HttpRequestException">Any other unsuccessful status, carried on the exception.</exception>
    public async Task<int?> FetchServerWatermarkAsync(string sessionId, CancellationToken ct, string? agentId = null) {
        var url = $"{baseUrl}/api/sessions/{sessionId}/last-line" + (agentId is not null ? $"?agentId={Uri.EscapeDataString(agentId)}" : "");
        using var resp = await http.GetWithRetryAsync(url, time, ct: ct);

        SessionDeletedException.ThrowIfDeleted(resp, sessionId);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (resp.StatusCode == HttpStatusCode.NoContent) return TranscriptImportLedger.NoLines;
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"watermark probe returned {(int)resp.StatusCode}", null, resp.StatusCode);

        var       body = await resp.Content.ReadAsStringAsync(ct);
        using var doc  = JsonDocument.Parse(body);

        return doc.RootElement.TryGetProperty("last_line_number", out var ln) && ln.ValueKind == JsonValueKind.Number
            ? ln.GetInt32()
            : null;
    }

    /// <summary>Names the session's repository on a transcript batch that carries nothing else, for a vendor whose
    /// session-start route takes none; true only on a success status.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public Task<bool> PostRepositoryAsync(string sessionId, HarnessId vendor, RepositoryPayload repository, CancellationToken ct) =>
        PostSyntheticHookAsync("transcript", new JsonObject {
            ["session_id"] = sessionId,
            ["lines"]      = new JsonArray(),
            ["vendor"]     = vendor.VendorId,
            ["repository"] = RepositoryDetection.BuildRepositoryNode(repository),
        }, ct);

    /// <summary>Posts <paramref name="payload"/> to <c>/hooks/{route}</c>; true only on a success status.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled: a cancelled import, not a failed post.</exception>
    public async Task<bool> PostSyntheticHookAsync(string route, JsonObject payload, CancellationToken ct) {
        try {
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp    = await http.PostWithRetryAsync($"{baseUrl}/hooks/{route}", content, time, ct: ct);
            return resp.IsSuccessStatusCode;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch {
            return false;
        }
    }
}
