using System.Net;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// The app's session-scoped HTTP calls, each on a client leased per call so a token the
/// hub refreshed is what HTTP sends too. Every failure is a value; nothing here throws past a
/// cancellation.
public static class ServerSessionHttp {
    public static PermissionResponder Responder(ICapacitorHttpClient? http, ProfileContext? profiles) => async (sessionId, requestId, payload, ct) => {
        var serverUrl = profiles?.Resolution.ServerUrl;
        if (http is null || profiles is null || string.IsNullOrEmpty(serverUrl)) return new(ServerRespondKind.Unreachable, "not_signed_in");
        try {
            var (client, status, _, _) = await http.ForWaitAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return new(ServerRespondKind.Unauthorized, "not_signed_in");
                var url = $"{serverUrl.TrimEnd('/')}/{ApiRoutes.PermissionResponse(sessionId, requestId)}";
                using var content = JsonContent.Create(payload, RemoteModelsJsonContext.Default.PermissionResponsePayload);
                using var response = await client.PostAsync(url, content, ct).ConfigureAwait(false);
                return response.StatusCode switch {
                    HttpStatusCode.OK or HttpStatusCode.NoContent => new(ServerRespondKind.Applied),
                    HttpStatusCode.NotFound => new(ServerRespondKind.NotPending),
                    HttpStatusCode.Unauthorized => new(ServerRespondKind.Unauthorized, "not_signed_in"),
                    HttpStatusCode.BadRequest => new(ServerRespondKind.Rejected, await ReasonAsync(response, ct).ConfigureAwait(false)),
                    _ => new(ServerRespondKind.Unreachable, $"server_status_{(int)response.StatusCode}"),
                };
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            return new(ServerRespondKind.Unreachable, ex.Message);
        }
    };

    public static SubagentEventsReader SubagentEventsReader(ICapacitorHttpClient? http, ProfileContext? profiles) => (sessionId, agentId, from, ct) =>
        ReadPageAsync(http, profiles, ApiRoutes.SubagentEvents(sessionId, agentId, from), ct);

    public static SessionEventsReader SessionEventsReader(ICapacitorHttpClient? http, ProfileContext? profiles) => (sessionId, from, limit, tail, ct) =>
        ReadPageAsync(http, profiles, tail is { } last ? ApiRoutes.SessionEventsTail(sessionId, from, last)
            : limit is { } max ? ApiRoutes.SessionEvents(sessionId, from, max) : ApiRoutes.SessionEvents(sessionId, from), ct);

    public static PendingInterruptsReader PendingInterruptsReader(ICapacitorHttpClient? http, ProfileContext? profiles) => async (sessionId, ct) => {
        var (page, notFound, unauthorized, failure) = await GetAsync(
            http, profiles, ApiRoutes.SessionPendingInterrupts(sessionId), RemoteModelsJsonContext.Default.PendingInterruptsPage, ct).ConfigureAwait(false);
        return new(page, notFound, unauthorized, failure);
    };

    /// Twice what Claude accepts for one image, so a real one always fits.
    public const int MaxPromptImageBytes = 10 * 1024 * 1024;

    /// The client's own timeout ends once headers arrive, so a body that stalls is cut off here.
    static readonly TimeSpan PromptImageBodyDeadline = TimeSpan.FromSeconds(30);

    /// Null for any failure, and for a body over <see cref="MaxPromptImageBytes"/>: a prompt image that cannot be
    /// read stays a file name.
    public static PromptImageDownload BlobReader(ICapacitorHttpClient? http, ProfileContext? profiles, TimeProvider time) => async (stream, ct) => {
        var serverUrl = profiles?.Resolution.ServerUrl;
        if (http is null || profiles is null || string.IsNullOrEmpty(serverUrl)) return null;
        try {
            var (client, status, _, _) = await http.ForWaitAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return null;
                using var response = await client.GetAsync(
                    $"{serverUrl.TrimEnd('/')}/api/blob/{Uri.EscapeDataString(stream)}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxPromptImageBytes) return null;
                using var timeout = new CancellationTokenSource(PromptImageBodyDeadline, time);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                return await ReadCappedAsync(response.Content, deadline.Token).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) {
            return null;
        }
    };

    // A body can arrive without a length, so the cap holds while reading too.
    static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken ct) {
        await using var body = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0) {
            if (buffer.Length + read > MaxPromptImageBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    static async Task<StreamEventsFetch> ReadPageAsync(ICapacitorHttpClient? http, ProfileContext? profiles, string route, CancellationToken ct) {
        var (page, notFound, unauthorized, failure) = await GetAsync(http, profiles, route, RemoteModelsJsonContext.Default.StreamEventsPage, ct).ConfigureAwait(false);
        return new(page, notFound, unauthorized, failure);
    }

    static async Task<(T? Value, bool NotFound, bool Unauthorized, string? Failure)> GetAsync<T>(
            ICapacitorHttpClient? http, ProfileContext? profiles, string route, JsonTypeInfo<T> type, CancellationToken ct) where T : class {
        var serverUrl = profiles?.Resolution.ServerUrl;
        if (http is null || profiles is null || string.IsNullOrEmpty(serverUrl)) return (null, false, false, null);
        try {
            var (client, status, _, _) = await http.ForWaitOrThrowAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return (null, false, true, null);
                using var response = await client.GetAsync($"{serverUrl.TrimEnd('/')}/{route}", ct).ConfigureAwait(false);
                response.ThrowIfSignInNotRenewed();
                if (response.StatusCode == HttpStatusCode.NotFound) return (null, true, false, null);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (null, false, true, null);
                if (!response.IsSuccessStatusCode) return (null, false, false, $"HTTP {(int)response.StatusCode}");
                return (await response.Content.ReadFromJsonAsync(type, ct).ConfigureAwait(false), false, false, null);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            return (null, false, false, ex.Message);
        }
    }

    static async Task<string> ReasonAsync(HttpResponseMessage response, CancellationToken ct) {
        try {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Prop("error")?.GetString() ?? text;
        } catch (Exception) when (!ct.IsCancellationRequested) {
            return "rejected";
        }
    }
}
