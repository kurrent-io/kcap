using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Export;

/// Facts already stored on a canonical event, lifted beside the vendor call so any ATIF reader
/// can use them. Nothing here is inferred from prose or from a tool's name.
internal static class AtifAction {
    public static JsonObject? ForCall(JsonObject call) {
        var action = new JsonObject();
        if (AtifExporter.Text(call, "tool_kind") is { Length: > 0 } kind) action["kind"] = kind;
        if (call["arguments"] is JsonObject arguments) {
            if (Command(arguments) is { Length: > 0 } command) action["command"] = command;
            var paths = Paths(arguments);
            if (paths.Count > 0) action["paths"] = paths;
            if ((AtifExporter.Text(arguments, "cwd") ?? AtifExporter.Text(arguments, "workdir")) is { Length: > 0 } cwd)
                action["cwd"] = Describe(cwd);
        }
        return action.Count == 0 ? null : action;
    }

    public static JsonObject? Status(JsonObject evt, JsonObject body) {
        var status = new JsonObject();
        if (ErrorFlag(evt, body) is { } error) status["is_error"] = error;
        if (ExitCode(evt, body) is { } code) {
            if (code is >= int.MinValue and <= int.MaxValue) status["exit_code"] = (int)code;
            else status["exit_code"] = code;
        }
        return status.Count == 0 ? null : status;
    }

    static string? Command(JsonObject arguments) {
        using var doc = JsonDocument.Parse(arguments.ToJsonString());
        return ToolCommandText.From(doc.RootElement);
    }

    static JsonArray Paths(JsonObject arguments) {
        var paths = new JsonArray();
        AddPath(paths, arguments, "file_path");
        AddPath(paths, arguments, "path");
        if (arguments["edits"] is JsonArray edits)
            foreach (var edit in edits.OfType<JsonObject>()) {
                AddPath(paths, edit, "file_path");
                AddPath(paths, edit, "path");
            }
        return paths;
    }

    static void AddPath(JsonArray paths, JsonObject owner, string key) {
        if (AtifExporter.Text(owner, key) is { Length: > 0 } path) paths.Add((JsonNode)Describe(path));
    }

    /// <summary>The recorded path, plus whether it is POSIX, a Windows path, or neither.
    /// A Windows path is split into its drive and segments. No POSIX prefix is chosen for it.</summary>
    internal static JsonObject Describe(string path) {
        var described = new JsonObject { ["text"] = path };
        if (path.Contains("://", StringComparison.Ordinal)) {
            described["shape"] = "other";
            return described;
        }
        if (path.StartsWith('/')) {
            described["shape"] = "posix";
            return described;
        }
        var drive = path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
        if (drive || path.Contains('\\')) {
            described["shape"] = "windows";
            if (drive) described["drive"] = path[..1];
            described["segments"] = Segments(drive ? path[2..] : path);
            return described;
        }
        described["shape"] = path.Contains(':') ? "other" : "posix";
        return described;
    }

    static JsonArray Segments(string path) {
        var segments = new JsonArray();
        foreach (var part in path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            segments.Add((JsonNode)JsonValue.Create(part)!);
        return segments;
    }

    static bool? ErrorFlag(JsonObject evt, JsonObject body) => Flag(body) ?? Flag(evt);

    /// A boolean <c>is_error</c> on an extension object. Null and any other shape are not a recorded flag.
    static bool? Flag(JsonObject owner) {
        if (owner["extensions"] is not JsonObject extensions) return null;
        foreach (var pair in extensions) {
            if (pair.Value is not JsonObject block) continue;
            if (block["is_error"] is JsonValue value && value.TryGetValue<bool>(out var recorded)) return recorded;
        }
        return null;
    }

    static long? ExitCode(JsonObject evt, JsonObject body) {
        var code = (Extension(body, "codex")?["exec"] as JsonObject)?["exit_code"]
            ?? (Extension(evt, "codex")?["exec"] as JsonObject)?["exit_code"];
        if (code is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var integer)) return integer;
        if (value.TryGetValue<long>(out var wide)) return wide;
        if (value.TryGetValue<double>(out var number) && double.IsFinite(number) && number == Math.Truncate(number)
            && number is >= long.MinValue and <= long.MaxValue)
            return (long)number;
        return null;
    }

    static JsonObject? Extension(JsonObject owner, string slug) => owner["extensions"]?[slug] as JsonObject;
}
