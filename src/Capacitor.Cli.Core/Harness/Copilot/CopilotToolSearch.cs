using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Harness.Copilot;

/// <summary>Copilot CLI's user-wide <c>toolSearch</c> setting. Off, Copilot sends every MCP tool definition with
/// every request; on, it defers them behind its tool search. kcap writes it only while it is absent, so a value
/// the user chose, either way, stays theirs and a later refresh never flips it back. A marker beside the settings
/// file records that kcap wrote it, and only then does remove take it back out.</summary>
public static class CopilotToolSearch {
    public const string Key = "toolSearch";

    public static string MarkerPath(string settingsPath) =>
        Path.Combine(Path.GetDirectoryName(settingsPath)!, ".kcap-tool-search");

    /// <summary>A marker that cannot be written only costs the revert on remove, so it never fails the edit. A value
    /// the user turned off drops the marker, or a <c>true</c> they set again later would read as kcap's and remove
    /// would take it out; a marker that cannot be dropped is therefore <see cref="SettingsEdit.Failed"/>.</summary>
    public static SettingsEdit Enable(string settingsPath) {
        var userTurnedOff = false;

        var edit = JsonSettingsFile.Edit(settingsPath, root => {
            if (root.ContainsKey(Key)) {
                userTurnedOff = !IsOn(root);

                return false;
            }

            root[Key] = true;

            return true;
        });

        if (edit == SettingsEdit.Changed) {
            try {
                File.WriteAllText(MarkerPath(settingsPath), "1");
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        } else if (userTurnedOff) {
            try {
                File.Delete(MarkerPath(settingsPath));
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return SettingsEdit.Failed;
            }
        }

        return edit;
    }

    /// <summary>Takes the setting back out only when kcap's marker shows kcap wrote it and it is still on; a value
    /// the user changed since stays, and the marker goes either way. The marker survives a failed edit so a retry
    /// can still tell the value is kcap's.</summary>
    public static CopilotToolSearchRelease Release(string settingsPath) {
        var marker = MarkerPath(settingsPath);

        if (!File.Exists(marker)) return IsTurnedOn(settingsPath) ? CopilotToolSearchRelease.LeftOn : CopilotToolSearchRelease.NotSet;

        var edit = JsonSettingsFile.Edit(settingsPath, root => IsOn(root) && root.Remove(Key), createIfMissing: false);

        if (edit is SettingsEdit.Malformed or SettingsEdit.Failed) return CopilotToolSearchRelease.Failed;

        try {
            File.Delete(marker);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return CopilotToolSearchRelease.Failed;
        }

        return edit == SettingsEdit.Changed ? CopilotToolSearchRelease.Reverted : CopilotToolSearchRelease.NotSet;
    }

    /// <summary>True only for an explicit <c>false</c>; an absent, unreadable or other value is not "off".</summary>
    public static bool IsTurnedOff(string settingsPath) => Read(settingsPath) is false;

    static bool IsTurnedOn(string settingsPath) => Read(settingsPath) is true;

    static bool IsOn(JsonObject root) => root[Key] is JsonValue value && value.TryGetValue(out bool on) && on;

    static bool? Read(string settingsPath) {
        try {
            if (!File.Exists(settingsPath)) return null;

            return JsonNode.Parse(File.ReadAllTextShared(settingsPath)) is JsonObject root
                && root[Key] is JsonValue value
                && value.TryGetValue(out bool on)
                    ? on
                    : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            return null;
        }
    }
}
