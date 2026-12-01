namespace Capacitor.App.ViewModels.GroupChats;

/// The chat's feed key while its session hosts a group. It names the host, never the main, so a main change keeps it.
public static class GroupFeedKey {
    const string Separator = "#group:";

    public static string For(string ownKey, string groupId) => $"{ownKey}{Separator}{groupId}";

    public static bool TryParse(string key, out string ownKey, out string groupId) {
        var at = key.LastIndexOf(Separator, StringComparison.Ordinal);
        if (at <= 0 || at + Separator.Length == key.Length) {
            ownKey = key;
            groupId = "";
            return false;
        }
        ownKey = key[..at];
        groupId = key[(at + Separator.Length)..];
        return true;
    }

    /// Marks made on the host session before the group existed stay with it: both keys file under ownKey.
    public static string MarksKeyOf(string key) => TryParse(key, out var ownKey, out _) ? ownKey : key;
}
