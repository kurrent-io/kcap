using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// Which call an id stands for. The id alone does not say: it can be used again in a later turn, or by an item that is
/// another call.
/// <param name="ItemType">The item Codex writes for a call of this tool; null for a tool that can have any.</param>
/// <param name="Turn">The turn that made the call; null when none was recorded before it.</param>
public sealed record CodexCallScope(string? ItemType, string? Turn) {
    /// <param name="ns">The call's `namespace`, which Codex writes apart from its name.</param>
    internal static CodexCallScope Of(string tool, string? ns, string? turn) => new(ItemTypeOf(tool, ns), turn);

    /// Whether <paramref name="turn"/> is known to have made the call, and not only may have.
    internal bool IsOf(string? turn) => turn is not null && Turn == turn;

    /// Whether a record of <paramref name="itemType"/> from <paramref name="turn"/> can be about the call.
    internal bool Covers(string itemType, string? turn) =>
        (Turn is null || turn is null || Turn == turn)
     // Codex makes the change itself when a command is a patch.
     && (ItemType is null || ItemType == itemType || ItemType == CodexItem.Command && itemType == CodexItem.Files);

    static string? ItemTypeOf(string tool, string? ns) {
        if (ns is { Length: > 0 }) return McpEndpoints.IsQualified(ns) ? CodexItem.Mcp : null;

        return tool switch {
            "exec_command" or "shell" or "shell_command" or "local_shell" or "container.exec" => CodexItem.Command,
            "apply_patch"                                                                     => CodexItem.Files,
            "web_search"                                                                      => CodexItem.Search,
            "view_image"                                                                      => CodexItem.Image,
            _ when McpEndpoints.IsQualified(tool)                                             => CodexItem.Mcp,
            _                                                                                 => null,
        };
    }
}
