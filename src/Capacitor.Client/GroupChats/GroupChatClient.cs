using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Http;
using Capacitor.Remote.Models;

namespace Capacitor.Client.GroupChats;

/// Each call leases its client, so a token the hub refreshed is what HTTP sends too.
public sealed class GroupChatClient(
        ICapacitorHttpClient http, Func<string?> serverUrl, Action<string, (string Key, string? Value)[]>? log = null) : IGroupChatClient {
    static RemoteModelsJsonContext Json => RemoteModelsJsonContext.Default;

    public Task<GroupChatCall<GroupChatWriteResponseDto>> CreateAsync(CreateGroupChatRequestDto request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChats, () => JsonContent.Create(request, Json.CreateGroupChatRequestDto), Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> InviteAsync(string groupId, InviteGroupChatParticipantRequestDto request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatParticipants(groupId),
            () => JsonContent.Create(request, Json.InviteGroupChatParticipantRequestDto), Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> MakeMainAsync(string groupId, string participantId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatMain(groupId),
            () => JsonContent.Create(new MakeGroupChatMainRequestDto { ParticipantId = participantId }, Json.MakeGroupChatMainRequestDto),
            Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> LeaveAsync(string groupId, string participantId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, ApiRoutes.GroupChatParticipant(groupId, participantId), null, Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> PostAsync(string groupId, PostGroupChatMessageRequestDto request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatMessages(groupId),
            () => JsonContent.Create(request, Json.PostGroupChatMessageRequestDto), Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> CancelTurnAsync(string groupId, Guid turnId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatTurnCancel(groupId, turnId), null, Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> AcceptOutputAsync(string groupId, Guid turnId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatTurnAcceptOutput(groupId, turnId), null, Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> RetryAsync(string groupId, Guid turnId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatTurnRetry(groupId, turnId), null, Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatWriteResponseDto>> CloseAsync(string groupId, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, ApiRoutes.GroupChatClose(groupId), null, Json.GroupChatWriteResponseDto, ct);

    public Task<GroupChatCall<GroupChatDetailDto>> GetAsync(string groupId, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, ApiRoutes.GroupChat(groupId), null, Json.GroupChatDetailDto, ct);

    public Task<GroupChatCall<GroupChatEntryPageDto>> EntriesAsync(string groupId, string? after, int limit, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, ApiRoutes.GroupChatEntries(groupId, after, limit), null, Json.GroupChatEntryPageDto, ct);

    async Task<GroupChatCall<T>> SendAsync<T>(
            HttpMethod method, string route, Func<HttpContent>? content, JsonTypeInfo<T> answer, CancellationToken ct) where T : class {
        var server = serverUrl();
        if (string.IsNullOrEmpty(server)) return new(GroupChatCallKind.Unknown);
        try {
            var (client, status, _, _) = await http.ForWaitAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return new(GroupChatCallKind.Unauthorized);
                using var request = new HttpRequestMessage(method, $"{server.TrimEnd('/')}/{route}") { Content = content?.Invoke() };
                using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
                switch (response.StatusCode) {
                    case HttpStatusCode.NotFound:     return new(GroupChatCallKind.NotFound);
                    case HttpStatusCode.Forbidden:    return new(GroupChatCallKind.Forbidden);
                    case HttpStatusCode.Unauthorized: return new(GroupChatCallKind.Unauthorized);
                    case HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity:
                        return await RefusalAsync(response, ct).ConfigureAwait(false) is { } code
                            ? new(GroupChatCallKind.Refused, Code: code)
                            : new(GroupChatCallKind.Unknown);
                }
                if (!response.IsSuccessStatusCode) return new(GroupChatCallKind.Unknown);
                var value = await response.Content.ReadFromJsonAsync(answer, ct).ConfigureAwait(false);
                return value is null ? new(GroupChatCallKind.Unknown) : new(GroupChatCallKind.Ok, value);
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            log?.Invoke("group_chat_call_failed",
                [("method", method.Method), ("route", route), ("exception_type", ex.GetType().Name), ("detail", ex.Message)]);
            return new(GroupChatCallKind.Unknown);
        }
    }

    static async Task<string?> RefusalAsync(HttpResponseMessage response, CancellationToken ct) {
        try {
            var refusal = await response.Content.ReadFromJsonAsync(Json.GroupChatRefusalDto, ct).ConfigureAwait(false);
            return string.IsNullOrEmpty(refusal?.Code) ? null : refusal.Code;
        } catch (JsonException) {
            return null;
        }
    }
}
