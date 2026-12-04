using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// The row a group's conversation belongs to: the host's while it is in the group, the main's once the host has left.
public static class GroupChatKeeper {
    /// Whether a row's membership can keep its group: a host that has not left, or a main.
    public static bool Keeps(GroupChatMembershipDto membership) =>
        membership is { Role: GroupChatRoles.Host, Left: false } or { Role: GroupChatRoles.Participant, IsMain: true, Left: false };

    /// Each group's keeper among <paramref name="rows"/>: its host row unless that one has left, else its main's row.
    public static IReadOnlyDictionary<string, string> KeeperKeys(IEnumerable<AgentRow> rows) {
        var keepers = new Dictionary<string, string>(StringComparer.Ordinal);
        var byGroup = rows.Where(r => r.GroupChat is not null).GroupBy(r => r.GroupChat!.GroupId, StringComparer.Ordinal);
        foreach (var group in byGroup) {
            var keeper = group.FirstOrDefault(r => r.GroupChat is { Role: GroupChatRoles.Host, Left: false })
                ?? group.FirstOrDefault(r => r.GroupChat is { Role: GroupChatRoles.Participant, IsMain: true, Left: false });
            if (keeper is not null) keepers[group.Key] = keeper.Key;
        }
        return keepers;
    }
}
