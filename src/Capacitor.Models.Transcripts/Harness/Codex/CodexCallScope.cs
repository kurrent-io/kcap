using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// Which call an id stands for. The id alone does not say: it can be used again in a later turn, or by an item that is
/// another call.
/// <param name="Tool">Null when no call with the id was seen, only its output.</param>
/// <param name="ItemType">The item Codex writes for a call of this tool; null for a tool that can have any.</param>
/// <param name="Turn">The turn its record names, or the one the source was in; null when neither is known.</param>
/// <param name="NamesTurn">Whether its events name the turn. The call and its result always agree on that.</param>
public sealed record CodexCallScope(string? Tool, string? ItemType, string? Turn, bool NamesTurn) {
    /// <param name="ns">The call's `namespace`, which Codex writes apart from its name.</param>
    internal static CodexCallScope Of(string tool, string? ns, string? turn, bool namesTurn) => new(tool, ItemTypeOf(tool, ns), turn, namesTurn);

    internal static CodexCallScope Unasked(string? turn) => new(null, null, turn, NamesTurn: true);

    internal bool IsAsked => Tool is not null;

    /// The turn as its events give it: empty when they have to name it and it is not known.
    internal string? NamedTurn => NamesTurn ? Turn ?? "" : null;

    /// Whether <paramref name="turn"/> is known to have made the call, and not only may have.
    internal bool IsOf(string? turn) => turn is not null && Turn == turn;

    /// Whether nothing is known against <paramref name="turn"/> having made the call.
    internal bool MayBeOf(string? turn) => Turn is null || turn is null || Turn == turn;

    /// Whether a record of <paramref name="itemType"/> from <paramref name="turn"/> can be about the call.
    internal bool Covers(string itemType, string? turn) =>
        MayBeOf(turn)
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
