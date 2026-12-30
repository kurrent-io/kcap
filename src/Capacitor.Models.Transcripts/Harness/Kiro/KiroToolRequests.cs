using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// What a Kiro tool call asks for, from the argument names its native tools take, older and current alike.
static class KiroToolRequests {
    public static ToolRequest Of(string name, Struct? arguments) => name switch {
        "fs_read" or "read" or "read_file" => ToolRequest.Native(KiroToolKinds.Of(name), Reads(arguments)),
        "fs_write"                => Write(arguments),
        "execute_bash" or "shell" => arguments.Str("command") is { } command ? ToolRequest.Shell(command, "command", arguments.Str("working_dir")) : new(AcpToolKind.Execute, ToolTerms.Via.Shell),
        "grep"                    => Native(name, arguments.Str("pattern") is { } query ? ToolOperations.SearchFiles(query, arguments.Str("path"), arguments.Str("include")) : null),
        "glob"                    => Native(name, arguments.Str("pattern") is { } glob ? ToolOperations.ListFiles(arguments.Str("path"), glob) : null),
        "web_search"              => ToolRequest.Native(AcpToolKind.Search, arguments.Str("query") is { } query ? ToolOperations.SearchWeb(query) : null),
        "web_fetch"               => Native(name, arguments.Str("url") is { } url ? ToolOperations.Fetch(url) : null),
        "thinking"                => Native(name),
        // An MCP tool arrives under its server's own name for it.
        _                         => ToolRequest.Opaque(KiroToolKinds.Of(name)),
    };

    static ToolRequest Native(string name, params IReadOnlyList<ToolOperation?> operations) => ToolRequest.Native(KiroToolKinds.Of(name), operations);

    /// One call can read several files, each in a mode of its own.
    static ToolOperation?[] Reads(Struct? arguments) =>
        arguments.Arr("operations") is { } operations ? [.. operations.SelectMany(o => Read(o.StructValue))]
        : arguments is not null ? Read(arguments)
        : [null];

    static ToolOperation?[] Read(Struct? read) {
        var path = read.Str("path");

        return read.Str("mode") switch {
            "Directory"           => [ToolOperations.ListFiles(path)],
            "Search"              => [read.Str("pattern") is { } query ? ToolOperations.SearchFiles(query, path) : null],
            "Image"               => read.Strings("image_paths") is { Count: > 0 } images ? [.. images.Select(ToolOperations.ViewMedia)] : [null],
            null or "Line" or "File" => [path is null ? null : Lines(path, read.Num("start_line"), read.Num("end_line"))],
            _                     => [null],
        };
    }

    /// A negative line counts back from the end of the file, which no range of first line and length can say.
    static ToolOperation Lines(string path, long? first, long? last) =>
        first is < 0 || last is < 0 ? ToolOperations.Read(path) : ToolOperations.Read(path, first, last is { } end ? end - (first ?? 1) + 1 : null);

    static ToolRequest Write(Struct? arguments) {
        var op = arguments.Str("command") == "create" ? ToolTerms.Change.Write : ToolTerms.Change.Edit;
        return Native("fs_write", arguments.Str("path") is { } path ? ToolOperations.Change(op, path) : null) with {
            Inputs = op == ToolTerms.Change.Write && arguments.Str("file_text") is not null ? [ToolRequest.Input(ToolTerms.Input.Content, "file_text")] : [],
        };
    }
}
