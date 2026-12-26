using System.Text.Json;
using Capacitor.Models.Transcripts.Harness.Codex;

namespace Capacitor.App.ViewModels;

/// The one-line detail a tool row shows beside its name, read from the call's input object. A
/// path under the session's root reads relative to it, the way the web UI shows it. The root is
/// the checkout the agent runs in. An older daemon sends no worktree, only its RepoPath — the
/// repository for a primary, the borrowed checkout for a reviewer — so a daemon worktree beneath
/// a repository root is stripped as well.
public static class ToolDetail {
    const int MaxLength = 80;
    const int MaxPathLength = 40;
    /// A question is read rather than scanned — the row wraps it instead of eliding — so the only
    /// cap on it is the one that keeps an unbounded prompt out of a notification body.
    const int MaxQuestionLength = 400;
    const int MaxArguments = 12;
    const string WorktreesSegment = "/.capacitor/worktrees/";

    static readonly string[] Keys = [
        "description", "command", "cmd", "file_path", "path", "notebook_path", "pattern", "query", "url", "skill", "prompt", "input",
    ];
    static readonly string[] PathKeys = ["file_path", "path", "notebook_path"];
    static readonly string[] PatchTextKeys = ["input", "command"];

    public static string From(string? inputJson, string? root = null, ToolCategory category = ToolCategory.Other) =>
        Read(inputJson, root, category, elidePaths: true).Text;

    /// What a person approving a call reads. An MCP tool's arguments have no known key that says what the call
    /// does, so each one is listed.
    public static string ForPermission(string toolName, string? inputJson, string? root = null) {
        if (!toolName.StartsWith("mcp__", StringComparison.Ordinal) || string.IsNullOrEmpty(inputJson)) return From(inputJson, root);
        try {
            using var doc = JsonDocument.Parse(inputJson);
            if (!doc.RootElement.IsObject) return "";
            var lines = doc.RootElement.EnumerateObject()
                .Select(p => TextElision.Middle(OneLine($"{p.Name}: {(p.Value.IsString ? p.Value.GetString() : p.Value.GetRawText())}"), MaxQuestionLength))
                .ToList();
            return lines.Count <= MaxArguments
                ? string.Join('\n', lines)
                : string.Join('\n', lines.Take(MaxArguments).Append($"+{lines.Count - MaxArguments} more"));
        } catch (JsonException) {
            return "";
        }
    }

    /// Chat trims paths against the row's measured width; notification and permission summaries
    /// use From's character budget instead.
    public static (string Text, bool IsPath) ForRow(string? inputJson, string? root = null, ToolCategory category = ToolCategory.Other) =>
        Read(inputJson, root, category, elidePaths: false);

    static (string Text, bool IsPath) Read(string? inputJson, string? root, ToolCategory category, bool elidePaths) {
        if (string.IsNullOrEmpty(inputJson)) return ("", false);
        try {
            using var doc = JsonDocument.Parse(inputJson);
            if (!doc.RootElement.IsObject) return ("", false);
            if (doc.RootElement.Arr("questions") is { } questions) {
                foreach (var item in questions.EnumerateArray()) {
                    if (item.Str("question") is { } text && text.Trim().Length > 0)
                        return (TextElision.End(FirstLine(text), MaxQuestionLength), false);
                }
            }
            if (category == ToolCategory.Question && doc.RootElement.Str("prompt") is { } prompt && prompt.Trim().Length > 0)
                return (TextElision.End(FirstLine(prompt), MaxQuestionLength), false);
            if (PatchTargets(doc.RootElement, category) is { } targets)
                return (PatchDetail(targets, root, elidePaths), targets.Count > 0);
            foreach (var key in Keys) {
                if (category == ToolCategory.Question && key == "prompt") continue;
                if (doc.RootElement.Str(key) is not { } s || s.Trim().Length == 0) continue;
                if (!PathKeys.Contains(key)) return (TextElision.Middle(FirstLine(s), MaxLength), false);
                var path = FirstLine(Relative(s.Trim(), root));
                return (elidePaths ? TextElision.Path(path, MaxPathLength) : path, true);
            }
        } catch (JsonException) { }
        return ("", false);
    }

    /// The files a patch call names; null when the input is not a patch, empty when it is one whose
    /// targets cannot be read. A Codex patch rides as <c>input</c> in its rollout and as
    /// <c>command</c> in its hook; a daemon's live edit lists <c>changes[].path</c>.
    public static IReadOnlyList<string>? PatchTargets(string? inputJson, ToolCategory category) {
        if (string.IsNullOrEmpty(inputJson)) return null;
        try {
            using var doc = JsonDocument.Parse(inputJson);
            return doc.RootElement.IsObject ? PatchTargets(doc.RootElement, category) : null;
        } catch (JsonException) {
            return null;
        }
    }

    static IReadOnlyList<string>? PatchTargets(JsonElement input, ToolCategory category) {
        foreach (var key in PatchTextKeys)
            if (CodexPatch.Targets(input.Str(key)) is { } targets) return targets;
        if (category != ToolCategory.Edit || input.Arr("changes") is not { } changes) return null;
        var paths = new List<string>();
        foreach (var change in changes.EnumerateArray()) {
            var path = change.Str("path")?.Trim();
            if (!string.IsNullOrEmpty(path) && !paths.Contains(path)) paths.Add(path);
        }
        return paths;
    }

    /// One file reads as its path; several as a list while it fits, then the first and a count.
    static string PatchDetail(IReadOnlyList<string> targets, string? root, bool elidePaths) {
        if (targets.Count == 0) return "";
        var paths = targets.Select(t => Relative(t, root)).ToList();
        var first = elidePaths ? TextElision.Path(paths[0], MaxPathLength) : paths[0];
        if (paths.Count == 1) return first;
        var list = string.Join(", ", paths);
        if (list.Length <= MaxLength) return list;
        var more = $" +{paths.Count - 1} more";
        return first + more;
    }

    /// The one argument a catalogued kcap row shows, first line only, elided like any detail.
    public static string ForKey(string? inputJson, string? key) {
        var raw = RawForKey(inputJson, key);
        return raw.Length > 0 ? TextElision.End(FirstLine(raw), MaxLength) : "";
    }

    /// A catalogued row still uses its declared key; only path keys defer elision to the view.
    public static (string Text, bool IsPath) ForKeyInRow(string? inputJson, string? key, string? root = null) {
        var raw = RawForKey(inputJson, key);
        return raw.Length > 0 && PathKeys.Contains(key)
            ? (Relative(raw, root), true)
            : (TextElision.End(raw, MaxLength), false);
    }

    public static string RawForKey(string? inputJson, string? key) {
        if (string.IsNullOrEmpty(inputJson) || string.IsNullOrEmpty(key)) return "";
        try {
            using var doc = JsonDocument.Parse(inputJson);
            if (!doc.RootElement.IsObject) return "";
            return doc.RootElement.Str(key) is { } s && s.Trim().Length > 0 ? FirstLine(s) : "";
        } catch (JsonException) {
            return "";
        }
    }

    public static string? ImageFile(string? inputJson) {
        foreach (var key in PathKeys) {
            var path = RawForKey(inputJson, key);
            if (path.Length == 0) continue;
            if (IsImageExtension(path)) return path;
        }
        return null;
    }

    /// The one file a row names, as an absolute path; null when it names none or several.
    public static string? FilePath(string? inputJson, string? key, ToolCategory category, string? root) {
        if (key is not null) return PathKeys.Contains(key) ? ResolvePreviewPath(RawForKey(inputJson, key), root) : null;
        if (PatchTargets(inputJson, category) is { } targets)
            return targets.Count == 1 ? ResolvePreviewPath(targets[0], root) : null;
        foreach (var pathKey in PathKeys)
            if (RawForKey(inputJson, pathKey) is { Length: > 0 } path) return ResolvePreviewPath(path, root);
        return null;
    }

    internal static string? ResolvePreviewPath(string? path, string? root) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try {
            if (Path.IsPathFullyQualified(path)) return path;
            return string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)
                ? null : Path.GetFullPath(path, root);
        } catch (ArgumentException) {
            return null;
        }
    }

    internal static bool IsImageExtension(string path) {
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".svg", StringComparison.OrdinalIgnoreCase);
    }

    /// For a tool nothing describes: the first string argument, in declaration order.
    public static string FirstString(string? inputJson) {
        if (string.IsNullOrEmpty(inputJson)) return "";
        try {
            using var doc = JsonDocument.Parse(inputJson);
            if (!doc.RootElement.IsObject) return "";
            foreach (var property in doc.RootElement.EnumerateObject()) {
                if (property.Value.IsString && property.Value.GetString() is { } s && s.Trim().Length > 0)
                    return TextElision.End(FirstLine(s), MaxLength);
            }
        } catch (JsonException) { }
        return "";
    }

    static string Relative(string path, string? root) {
        if (string.IsNullOrEmpty(root)) return path;
        var prefix = root.TrimEnd('/') + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return path;
        var rest = path[prefix.Length..];
        if (rest.StartsWith(WorktreesSegment[1..], StringComparison.Ordinal)) {
            var afterWorktree = rest.IndexOf('/', WorktreesSegment.Length - 1);
            if (afterWorktree >= 0) rest = rest[(afterWorktree + 1)..];
        }
        return rest.Length == 0 ? path : rest;
    }

    /// Keeps every line's text, so what follows a break is not dropped unseen.
    static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static string FirstLine(string text) {
        var line = text.Trim();
        var newline = line.IndexOfAny(['\r', '\n']);
        return newline < 0 ? line : line[..newline].TrimEnd();
    }
}
