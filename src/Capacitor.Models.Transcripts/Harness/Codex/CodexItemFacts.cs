using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// The call and the result a Codex item stands for. One item is one occurrence: what it was asked and how it ended.
static class CodexItemFacts {
    public static ToolCallInfo Call(CodexItem item) {
        var call = new ToolCallInfo { CallId = item.Id, ToolName = Name(item), Arguments = Arguments(item) };
        Request(item, call.Arguments).ApplyTo(call);
        if (item.Type == CodexItem.Mcp && Origin(item) is { } origin) call.Extensions[CodexExtension.Slug] = origin;
        return call;
    }

    /// Everything the item says about how it ended. Null for an item that has no end to report, as viewing an image.
    public static ToolResultReceived? Result(CodexItem item) {
        if (item.Type == CodexItem.Image) return null;

        var result  = new ToolResultReceived { CallId = item.Id, Outcome = Outcome(item), Origin = ToolTerms.Origin.Reported };
        var details = new ToolResultDetails();
        if (item.DurationMs is { } duration) details.DurationMs = duration;

        switch (item.Type) {
            case CodexItem.Command:
                if (item.Output is { Length: > 0 } output) result.Result = output;
                if (item.ExitCode is >= int.MinValue and <= int.MaxValue and var exit) details.ExitCode = (int)exit;
                break;
            case CodexItem.Files:
                // A patch that failed or was declined lists the changes it asked for.
                if (result.Outcome == ToolTerms.Outcome.Succeeded && CodexFileChanges.Read(item.Json.Prop("changes")) is { } changes)
                    details.AppliedChanges = new() { Items = { changes } };
                break;
            case CodexItem.Mcp:
                Mcp(item, result, details);
                break;
            case CodexItem.Dynamic when item.Json.Arr("contentItems") is { } content && content.GetArrayLength() > 0:
                result.Result = content.GetRawText();
                break;
            case CodexItem.Search:
            case CodexItem.Extension:
                if (item.Json.Arr("results") is { } hits) {
                    result.Result = hits.GetRawText();
                    if (item.Json.Obj("action")?.Str("type") == "search") details.Matches = (uint)hits.GetArrayLength();
                } else result.Origin = ToolTerms.Origin.Synthetic;
                break;
        }

        if (details.CalculateSize() > 0) {
            ToolBudget.Fit(details);
            result.Details = details;
        }

        return result;
    }

    static void Mcp(CodexItem item, ToolResultReceived result, ToolResultDetails details) {
        if (item.Json.Obj("result") is { } response) {
            result.Result     = response.GetRawText();
            details.McpResult = new() { BodyFormat = ToolTerms.CallToolResult };
            if (response.Bool("isError") is { } isError) details.McpResult.IsError = isError;
            if (details.McpResult.IsError) details.McpResult.ErrorKind = ToolTerms.McpError.Tool;
        } else if (item.Json.Obj("error")?.Str("message") is { Length: > 0 } error) result.Result = error;
    }

    /// An exit code or an error flag says more than a status does: a command that ran to its end can have failed.
    static string Outcome(CodexItem item) =>
        item.Status == "declined" ? ToolTerms.Outcome.Denied
        : item.ExitCode is { } exit ? exit == 0 && item.Status != "failed" ? ToolTerms.Outcome.Succeeded : ToolTerms.Outcome.Failed
        : item.Json.Obj("result")?.Bool("isError") == true || item.Json.Obj("error") is not null || item.Json.Bool("success") == false ? ToolTerms.Outcome.Failed
        : item.Status switch {
            "completed"                        => ToolTerms.Outcome.Succeeded,
            "failed"                           => ToolTerms.Outcome.Failed,
            "interrupted" or "cancelled"       => ToolTerms.Outcome.Cancelled,
            // Hits are the one sign a search gives that it worked.
            _ when item.IsWebSearch && item.Json.Arr("results") is not null => ToolTerms.Outcome.Succeeded,
            _                                  => ToolTerms.Outcome.Unknown,
        };

    static string Name(CodexItem item) => item.Type switch {
        CodexItem.Mcp or CodexItem.Dynamic or CodexItem.Collab => item.Json.Str("tool") ?? item.RecordedType,
        CodexItem.Extension                                    => item.Json.Str("kind") ?? item.RecordedType,
        _                                                      => item.RecordedType,
    };

    static Struct Arguments(CodexItem item) => item.Type switch {
        CodexItem.Mcp or CodexItem.Dynamic => item.Arguments switch {
            { IsObject: true } arguments => TranscriptText.StructOf(arguments),
            { IsNull: false } value      => TranscriptText.Wrap("arguments", value),
            _                            => new(),
        },
        CodexItem.Command => Fields(item, "command"),
        CodexItem.Files   => Fields(item, "changes"),
        CodexItem.Image   => Fields(item, "path"),
        CodexItem.Collab  => Fields(item, "prompt", "receiverThreadIds"),
        _                 => Fields(item, "query", "action"),
    };

    static Struct Fields(CodexItem item, params ReadOnlySpan<string> names) {
        var arguments = new Struct();
        foreach (var name in names)
            if (item.Json.Prop(name) is { IsNull: false } value) arguments.Fields[name] = Value.Parser.ParseJson(value.GetRawText());

        return arguments;
    }

    static ToolRequest Request(CodexItem item, Struct arguments) {
        switch (item.Type) {
            case CodexItem.Mcp:
                return ToolRequest.McpCall(Endpoint(item));
            case CodexItem.Command:
                return CodexToolRequests.Command(arguments, "command", item.Cwd);
            case CodexItem.Files:
                return ToolRequest.Native(AcpToolKind.Edit, [.. (CodexFileChanges.Read(item.Json.Prop("changes")) ?? []).Select(c => ToolOperations.Change(c.Op, c.Path, c.HasTo ? c.To : null))]);
            case CodexItem.Image:
                return ToolRequest.Native(AcpToolKind.Read, arguments.Str("path") is { } path ? ToolOperations.ViewMedia(path) : null);
            case CodexItem.Collab:
                return CodexToolRequests.Agent(item.Json.Str("tool") ?? "", arguments.Strings("receiverThreadIds") ?? []);
            case CodexItem.Dynamic:
                return ToolRequest.Opaque(AcpToolKind.Other);
            default:
                return CodexToolRequests.WebSearch(arguments.Obj("action"), arguments.Str("query"));
        }
    }

    public static ToolMcpEndpoint? Endpoint(CodexItem item) {
        if (item.Json.Str("server") is not { Length: > 0 } server || item.Json.Str("tool") is not { Length: > 0 } tool) return null;

        var endpoint = McpEndpoints.Reported(server, tool);
        if (item.Json.Bool("readOnlyHint") is { } hint) endpoint.ReadOnlyHint = hint;
        return endpoint;
    }

    /// Where Codex got the tool from, which no shared field has a place for.
    static Struct? Origin(CodexItem item) {
        var origin = new Struct();
        if (item.Json.Str("pluginId") is { } plugin) origin.Fields["plugin_id"]                = Value.ForString(plugin);
        if (item.Json.Str("environmentId") is { } environment) origin.Fields["environment_id"] = Value.ForString(environment);
        return origin.Fields.Count > 0 ? origin : null;
    }
}
