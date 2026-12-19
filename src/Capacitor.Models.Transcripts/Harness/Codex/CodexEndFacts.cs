using System.Text.Json;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// What the records Codex writes beside a call's output say about how the call ended. The vendor's own block keeps only
/// what no typed field holds.
static class CodexEndFacts {
    public static ToolResultAmended Command(JsonElement end) {
        var evidence = new ToolResultAmended { Outcome = ToolTerms.Outcome.Unknown };
        var details  = new ToolResultDetails();
        if (end.Num("exit_code") is >= int.MinValue and <= int.MaxValue and var exit) {
            details.ExitCode = (int)exit;
            evidence.Outcome = exit == 0 ? ToolTerms.Outcome.Succeeded : ToolTerms.Outcome.Failed;
        }
        if (end.Str("status") == "declined") evidence.Outcome = ToolTerms.Outcome.Denied;
        if (CodexItem.Milliseconds(end.Obj("duration")) is { } duration) details.DurationMs = duration;
        if (details.CalculateSize() > 0) evidence.Details = details;

        var exec = new Struct();
        if (end.Str("stderr") is { Length: > 0 } stderr) exec.Fields["stderr"] = Value.ForString(stderr);
        if (end.Arr("parsed_cmd") is { } parsed && parsed.GetArrayLength() > 0) exec.Fields["parsed_cmd"] = Value.Parser.ParseJson(parsed.GetRawText());
        return With(evidence, CodexExtension.Exec, exec);
    }

    public static ToolResultAmended Patch(JsonElement end) {
        var succeeded = end.Bool("success");
        var evidence  = new ToolResultAmended {
            Outcome = end.Str("status") == "declined" ? ToolTerms.Outcome.Denied
                    : succeeded switch { true => ToolTerms.Outcome.Succeeded, false => ToolTerms.Outcome.Failed, _ => ToolTerms.Outcome.Unknown },
        };

        var changes = end.Prop("changes");
        // A patch that failed can have changed some of its files, and lists the ones it was asked to change.
        if (succeeded == true && CodexFileChanges.Read(changes) is { } applied) {
            evidence.Details = new() { AppliedChanges = new() { Items = { applied } } };
            ToolBudget.Fit(evidence.Details);
        }

        return With(evidence, CodexExtension.Patch, Diffs(changes));
    }

    /// A completed item, as evidence for the call that has its id. Its output is the one the call's own record has.
    public static ToolResultAmended Item(CodexItem item, ToolResultReceived result) {
        var evidence = new ToolResultAmended { Outcome = result.Outcome, Details = result.Details };
        // The marker is about the body, which is not part of the evidence.
        if (evidence.Details?.McpResult is { } answer) {
            answer.ClearBodyFormat();
            if (answer.CalculateSize() == 0) evidence.Details.McpResult = null;
        }

        if (item.Type == CodexItem.Mcp && CodexItemFacts.Endpoint(item) is { } endpoint) (evidence.Details ??= new()).Mcp = endpoint;
        return item.Type == CodexItem.Files ? With(evidence, CodexExtension.Patch, Diffs(item.Json.Prop("changes"))) : evidence;
    }

    /// The text of each change, which the typed list of changed files does not carry.
    static Struct Diffs(JsonElement? changes) {
        var patch = new Struct();
        if (changes is not { IsObject: true } files) return patch;

        var diffs = new List<Value>();
        foreach (var file in files.EnumerateObject()) {
            var diff = new Struct();
            diff.Fields["file_path"] = Value.ForString(file.Name);
            if (file.Value.Str("unified_diff") is { } unified) diff.Fields["unified_diff"] = Value.ForString(unified);
            if (file.Value.Str("content") is { } content) diff.Fields["content"]           = Value.ForString(content);
            if (diff.Fields.Count > 1) diffs.Add(Value.ForStruct(diff));
        }

        if (diffs.Count > 0) patch.Fields["changes"] = Value.ForList([.. diffs]);
        return patch;
    }

    static ToolResultAmended With(ToolResultAmended evidence, string field, Struct block) {
        if (block.Fields.Count == 0) return evidence;

        var extension = new Struct();
        extension.Fields[field]                  = Value.ForStruct(block);
        evidence.Extensions[CodexExtension.Slug] = extension;
        return evidence;
    }
}
