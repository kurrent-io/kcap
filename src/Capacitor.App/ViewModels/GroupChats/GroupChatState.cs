using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// A group's detail with every entry read so far, in cursor order.
public sealed record GroupChatState(GroupChatDetailDto Detail, IReadOnlyList<GroupChatEntryDto> Entries) {
    /// The host when the detail names no main; null when it lists no participants.
    public GroupChatParticipantDto? Main => Detail.Participants.FirstOrDefault(p => p.IsMain) ?? Detail.Participants.FirstOrDefault(p => p.IsHost);
    public bool IsOpen => Detail.State == GroupChatStates.Open;

    /// Equal when the detail reads the same and the same entries were read: each read deserializes fresh arrays, and a
    /// state that differs only by them must not rebuild the chat. Entries only grow, deduplicated by cursor.
    public bool Equals(GroupChatState? other) =>
        other is not null && (ReferenceEquals(this, other) || SameDetail(Detail, other.Detail)
            && Entries.Count == other.Entries.Count && (Entries.Count == 0 || Entries[^1].Cursor == other.Entries[^1].Cursor));

    public override int GetHashCode() => HashCode.Combine(Detail.GroupId, Detail.State, Detail.MainParticipantId, Entries.Count);

    static bool SameDetail(GroupChatDetailDto a, GroupChatDetailDto b) =>
        a with { Participants = [], Turns = [] } == b with { Participants = [], Turns = [] }
        && a.Turns.SequenceEqual(b.Turns)
        && a.Participants.Length == b.Participants.Length
        && a.Participants.Zip(b.Participants).All(p =>
            p.First with { EarlierSessionIds = [] } == p.Second with { EarlierSessionIds = [] }
            && p.First.EarlierSessionIds.SequenceEqual(p.Second.EarlierSessionIds, StringComparer.Ordinal));

    /// The vendor of the participant that wrote this session; null for a session the group does not link.
    public string? VendorOf(string sessionId) =>
        Detail.Participants.FirstOrDefault(p => p.SessionId == sessionId || p.EarlierSessionIds.Contains(sessionId)
            || p.IntroducedSessionId == sessionId)?.Vendor
        ?? (Detail.HostSessionId == sessionId ? Detail.Participants.FirstOrDefault(p => p.IsHost)?.Vendor : null);
}
