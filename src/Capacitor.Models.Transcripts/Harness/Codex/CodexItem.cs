using System.Text.Json;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// An item of a Codex turn. A rollout writes it with `PascalCase` types and `snake_case` fields, the app server with
/// `camelCase` for both; a field added to both at once is `camelCase` in either.
readonly record struct CodexItem(JsonElement Json) {
    public const string Command  = "commandExecution";
    public const string Files    = "fileChange";
    public const string Mcp      = "mcpToolCall";
    public const string Dynamic  = "dynamicToolCall";
    public const string Collab   = "collabAgentToolCall";
    public const string Image    = "imageView";
    public const string Search   = "webSearch";
    public const string Extension = "extension";

    /// The kind of an extension item that is a web search.
    public const string SearchExtension = "web.search";

    public string Id => Json.Str("id") ?? "";

    /// As it was written.
    public string RecordedType => Json.Str("type") ?? "";

    public string Type => RecordedType is [var first, .. var rest] ? char.ToLowerInvariant(first) + rest : "";

    public bool IsWebSearch => Type == Search || Type == Extension && Json.Str("kind") == SearchExtension;

    /// An item that is a tool of its own. Text, reasoning, compaction and a subagent's activity are not, and an extension
    /// of an unknown kind may not be.
    public bool IsCall => Type is Command or Files or Mcp or Dynamic or Collab or Image || IsWebSearch;

    /// The type of every item that can be a call's, the two kinds of web search under one.
    public string CallType => IsWebSearch ? Search : Type;

    /// The type of the item Codex writes for a call of a tool; null for one that can have any.
    /// <param name="ns">The call's `namespace`, which Codex writes apart from its name.</param>
    public static string? TypeFor(string tool, string? ns) {
        if (ns is { Length: > 0 }) return McpEndpoints.IsQualified(ns) ? Mcp : null;

        return tool switch {
            "exec_command" or "shell" or "shell_command" or "local_shell" or "container.exec" => Command,
            "apply_patch"                                                                     => Files,
            "web_search"                                                                      => Search,
            "view_image"                                                                      => Image,
            _ when McpEndpoints.IsQualified(tool)                                             => Mcp,
            _                                                                                 => null,
        };
    }

    public string? Status => Json.Str("status");

    public long? ExitCode => Json.Num("exit_code") ?? Json.Num("exitCode");

    public string? Output => Json.Str("aggregated_output") ?? Json.Str("aggregatedOutput");

    public JsonElement? Arguments => Json.Prop("arguments");

    public uint? DurationMs => Count(Json.Num("durationMs") ?? Json.Num("duration_ms")) ?? Milliseconds(Json.Obj("duration"));

    /// A `file://` address loses its scheme.
    public string? Cwd =>
        Json.Str("cwd") is not { Length: > 0 } cwd ? null
        : cwd.StartsWith("file://", StringComparison.Ordinal) ? Uri.TryCreate(cwd, UriKind.Absolute, out var address) ? address.LocalPath : null
        : cwd;

    /// A duration as Rust writes one, in whole seconds and the nanoseconds over.
    public static uint? Milliseconds(JsonElement? duration) =>
        duration is { } given && given.Num("secs") is >= 0 and <= uint.MaxValue / 1000 and var seconds ? Count(seconds * 1000 + (given.Num("nanos") ?? 0) / 1_000_000) : null;

    static uint? Count(long? value) => value is >= 0 and <= uint.MaxValue ? (uint)value.Value : null;
}
