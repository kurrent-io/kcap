using Capacitor.Remote.Models;

namespace Capacitor.Client.GroupChats;

/// A group the viewer may not read answers <see cref="GroupChatCallKind.NotFound"/>, exactly like a missing one.
public interface IGroupChatClient {
    Task<GroupChatCall<GroupChatWriteResponseDto>> CreateAsync(CreateGroupChatRequestDto request, CancellationToken ct);
    Task<GroupChatCall<GroupChatWriteResponseDto>> InviteAsync(string groupId, InviteGroupChatParticipantRequestDto request, CancellationToken ct);
    Task<GroupChatCall<GroupChatWriteResponseDto>> MakeMainAsync(string groupId, string participantId, CancellationToken ct);
    /// Takes a participant out of the group and ends its session. The host may leave only once another agent is main and
    /// running; the server refuses an earlier leave with main_not_ready.
    Task<GroupChatCall<GroupChatWriteResponseDto>> LeaveAsync(string groupId, string participantId, CancellationToken ct);
    Task<GroupChatCall<GroupChatWriteResponseDto>> PostAsync(string groupId, PostGroupChatMessageRequestDto request, CancellationToken ct);
    Task<GroupChatCall<GroupChatWriteResponseDto>> CancelTurnAsync(string groupId, Guid turnId, CancellationToken ct);
    /// Settles an unclear turn with the agent's latest output.
    Task<GroupChatCall<GroupChatWriteResponseDto>> AcceptOutputAsync(string groupId, Guid turnId, CancellationToken ct);
    /// Runs an unclear or failed turn again.
    Task<GroupChatCall<GroupChatWriteResponseDto>> RetryAsync(string groupId, Guid turnId, CancellationToken ct);
    /// Ends the conversation: the guests stop and the host carries on as a normal session.
    Task<GroupChatCall<GroupChatWriteResponseDto>> CloseAsync(string groupId, CancellationToken ct);
    Task<GroupChatCall<GroupChatDetailDto>> GetAsync(string groupId, CancellationToken ct);
    Task<GroupChatCall<GroupChatEntryPageDto>> EntriesAsync(string groupId, string? after, int limit, CancellationToken ct);
}
