namespace Capacitor.Cli.Core.Mcp;

/// <summary>An entry of an agent's config under a name kcap registers, or did.</summary>
/// <param name="Args">What its command is started with; empty when that cannot be read.</param>
/// <param name="Owner">Who wrote what it holds, as far as its config format can tell.</param>
public sealed record KcapMcpEntry(string Name, IReadOnlyList<string> Args, KcapMcpEntry.Writer Owner) {
    public enum Writer {
        /// <summary>Written by the user, or changed since kcap wrote it.</summary>
        User,

        /// <summary>Nothing shows that kcap wrote it, but all of it except <see cref="Args"/> is what kcap writes.</summary>
        LooksLikeKcap,
        Kcap,
    }
}
