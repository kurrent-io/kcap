using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// The `*** Begin Patch` text that `apply_patch` tools take, read for the changes it requests.
public static class PatchEnvelope {
    const string Begin  = "*** Begin Patch";
    const string Add    = "*** Add File:";
    const string Update = "*** Update File:";
    const string Delete = "*** Delete File:";
    const string Move   = "*** Move to:";

    /// One change per file header, in order; null when the text is not a patch. A header must start its line: a line of a
    /// file's own text opens with a space, a plus or a minus.
    public static IReadOnlyList<ToolOperation>? Read(string? text) {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var lines = text.Split('\n');
        var first = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (lines[first].Trim() != Begin) return null;

        var changes = new List<ToolOperation>();
        foreach (var raw in lines.Skip(first + 1)) {
            var line = raw.TrimEnd();
            if (Path(line, Add) is { } added) changes.Add(ToolOperations.Change(ToolTerms.Change.Create, added));
            else if (Path(line, Update) is { } updated) changes.Add(ToolOperations.Change(ToolTerms.Change.Edit, updated));
            else if (Path(line, Delete) is { } deleted) changes.Add(ToolOperations.Change(ToolTerms.Change.Delete, deleted));
            // A move is written under the update of the file it moves.
            else if (Path(line, Move) is { } to && changes is [.., { FileChange: { Op: ToolTerms.Change.Edit } moved }])
                changes[^1] = ToolOperations.Change(ToolTerms.Change.Move, moved.Path, to);
        }

        return changes;
    }

    static string? Path(string line, string header) =>
        line.StartsWith(header, StringComparison.Ordinal) && line[header.Length..].Trim() is { Length: > 0 } path ? path : null;
}
