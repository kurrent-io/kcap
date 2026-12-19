using System.Text.Json;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// The files a patch touched, as Codex reports them: a map from path in a rollout, a list in the app server's items.
static class CodexFileChanges {
    /// Null when the report is missing or leaves out what it did to a file.
    public static IReadOnlyList<ToolFileChange>? Read(JsonElement? changes) {
        if (changes is not { } reported) return null;

        var read = new List<ToolFileChange>();
        if (reported.IsObject) {
            foreach (var file in reported.EnumerateObject()) {
                if (Change(file.Name, file.Value.Str("type"), file.Value.Str("move_path")) is not { } change) return null;
                read.Add(change);
            }
        } else if (reported.IsArray) {
            foreach (var file in reported.EnumerateArray()) {
                var kind = file.Obj("kind");
                var type = kind is { } k ? k.Str("type") : file.Str("kind");
                var to   = kind is { } m ? m.Str("move_path") ?? m.Str("movePath") : null;
                if (Change(file.Str("path"), type, to) is not { } change) return null;
                read.Add(change);
            }
        } else return null;

        return read;
    }

    static ToolFileChange? Change(string? path, string? type, string? to) => (path, type) switch {
        (null or "", _) => null,
        (_, "add")      => ToolOperations.FileChange(ToolTerms.Change.Create, path),
        (_, "delete")   => ToolOperations.FileChange(ToolTerms.Change.Delete, path),
        (_, "update")   => to is { Length: > 0 } ? ToolOperations.FileChange(ToolTerms.Change.Move, path, to) : ToolOperations.FileChange(ToolTerms.Change.Edit, path),
        _               => null,
    };
}
