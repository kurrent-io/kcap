using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// A group's detail with every entry read so far, in cursor order.
public sealed record GroupChatState(GroupChatDetailDto Detail, IReadOnlyList<GroupChatEntryDto> Entries) {
    public GroupChatParticipantDto Main => Detail.Participants.Single(p => p.IsMain);
    public bool IsOpen => Detail.State == GroupChatStates.Open;

    /// The vendor of the participant that wrote this session; null for a session the group does not link.
    public string? VendorOf(string sessionId) =>
        Detail.Participants.FirstOrDefault(p => p.SessionId == sessionId || p.EarlierSessionIds.Contains(sessionId)
            || p.IntroducedSessionId == sessionId)?.Vendor
        ?? (Detail.HostSessionId == sessionId ? Detail.Participants.FirstOrDefault(p => p.IsHost)?.Vendor : null);
}
