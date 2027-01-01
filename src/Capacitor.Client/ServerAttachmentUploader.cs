using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Recording;
using Capacitor.Models.Transcripts;

namespace Capacitor.Client;

/// Uploads staged chips to the server's temp attachment store and hands back their ids. Every
/// failure is a value; nothing throws past cancellation.
public sealed class ServerAttachmentUploader(ICapacitorHttpClient? http, ProfileContext? profiles) : IAttachmentUploader {
    public const string UnexpectedResponse = "the server returned an unexpected upload response";

    public async Task<UploadOutcome> UploadAsync(IReadOnlyList<StagedAttachment> files, CancellationToken ct) {
        var serverUrl = profiles?.Resolution.ServerUrl;
        if (http is null || profiles is null || string.IsNullOrEmpty(serverUrl)) return UploadOutcome.Unauthorized("not_signed_in");
        try {
            var (client, status, _, _) = await http.ForWaitOrThrowAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return UploadOutcome.Unauthorized("not_signed_in");
                using var content = new MultipartFormDataContent();
                foreach (var file in files) {
                    var part = new ByteArrayContent(file.Bytes.ToArray());
                    part.Headers.ContentType = MediaTypeHeaderValue.Parse(file.ContentType);
                    content.Add(part, "files", file.FileName);
                }
                using var response = await client.PostAsync($"{serverUrl.TrimEnd('/')}/api/attachments/upload", content, ct).ConfigureAwait(false);
                response.ThrowIfSignInNotRenewed();
                switch (response.StatusCode) {
                    case HttpStatusCode.OK:
                        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        return ParseIds(body, files.Count);
                    case HttpStatusCode.Unauthorized: return UploadOutcome.Unauthorized("not_signed_in");
                    case HttpStatusCode.Forbidden: return UploadOutcome.Rejected(UploadOutcome.Forbidden);
                    case HttpStatusCode.RequestEntityTooLarge: return UploadOutcome.Rejected(UploadOutcome.TooLarge);
                    case HttpStatusCode.UnsupportedMediaType: return UploadOutcome.Rejected(UploadOutcome.UnsupportedType);
                    case HttpStatusCode.TooManyRequests: return UploadOutcome.Unreachable(UploadOutcome.RateLimited);
                    case HttpStatusCode.BadRequest:
                        await LogBadRequestAsync(response.Content, ct).ConfigureAwait(false);
                        return UploadOutcome.Rejected("bad_request");
                    case >= HttpStatusCode.InternalServerError: return UploadOutcome.Unreachable(UploadOutcome.ServerFailed);
                    default: return UploadOutcome.Unreachable($"server_status_{(int)response.StatusCode}");
                }
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (HttpRequestException ex) {
            Console.Error.WriteLine($"kcap: attachment upload failed: {ex.HttpRequestError}");
            return UploadOutcome.Unreachable("upload_failed");
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: attachment upload failed: {ex.GetType().Name}");
            return UploadOutcome.Unreachable("upload_failed");
        }
    }

    static async Task LogBadRequestAsync(HttpContent content, CancellationToken ct) {
        const int MaxDiagnosticChars = 4096;
        try {
            using var reader = new StreamReader(await content.ReadAsStreamAsync(ct).ConfigureAwait(false));
            var buffer = new char[MaxDiagnosticChars + 1];
            var count = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            var detail = count switch {
                0 => "no response body",
                > MaxDiagnosticChars => "response body exceeds the diagnostic size limit",
                _ => JsonEncodedText.Encode(SecretRedactor.RedactLine(new string(buffer, 0, count))).ToString(),
            };
            Console.Error.WriteLine($"kcap: attachment upload rejected (HTTP 400): {detail}");
        } catch (Exception ex) when (ex is IOException or HttpRequestException) {
            Console.Error.WriteLine($"kcap: attachment upload rejected (HTTP 400), response unreadable: {ex.GetType().Name}");
        }
    }

    internal static UploadOutcome ParseIds(string body, int expected) {
        try {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.IsArray || doc.RootElement.GetArrayLength() != expected) return UploadOutcome.Rejected(UnexpectedResponse);
            var ids = new List<string>(expected);
            foreach (var element in doc.RootElement.EnumerateArray()) {
                if (element.Str("id") is not { } id) return UploadOutcome.Rejected(UnexpectedResponse);
                ids.Add(id);
            }
            if (AttachmentIds.Validate(ids) is not null || (ids.Count == 0 && expected > 0)) return UploadOutcome.Rejected(UnexpectedResponse);
            return new UploadOutcome(UploadKind.Uploaded, ids, null);
        } catch (JsonException) {
            return UploadOutcome.Rejected(UnexpectedResponse);
        }
    }
}
