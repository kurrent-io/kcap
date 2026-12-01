using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// A group's detail with every entry read so far, in cursor order.
public sealed record GroupChatState(GroupChatDetailDto Detail, IReadOnlyList<GroupChatEntryDto> Entries) {
    public GroupChatParticipantDto Main => Detail.Participants.Single(p => p.IsMain);
    public bool IsOpen => Detail.State == GroupChatStates.Open;
}
