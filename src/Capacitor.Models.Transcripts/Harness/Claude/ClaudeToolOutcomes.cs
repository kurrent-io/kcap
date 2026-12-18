using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Claude;

/// What a Claude tool result says happened. Claude Code describes it in `is_error`, in sentences of its own that open an
/// error's text, and in the line's `toolUseResult`, whose shape is the tool's.
static partial class ClaudeToolOutcomes {
    const string Rejected = "The user doesn't want to proceed with this tool use.";

    /// <param name="tool">Null when the call was not seen, which leaves the shape of <paramref name="report"/> unknown.</param>
    /// <param name="report">The line's `toolUseResult`; null when the line holds several results, as it names none.</param>
    public static (string Outcome, ToolResultDetails Details) Of(string? tool, string body, bool isError, JsonElement? report) {
        var details = new ToolResultDetails();
        var outcome = isError ? Failure(body, report) : ToolTerms.Outcome.Succeeded;
        if (tool is null) return (outcome, details);

        if (tool is "Bash" or "PowerShell") {
            if (isError && ExitCode().Match(body) is { Success: true } exit) details.ExitCode = int.Parse(exit.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            if (report?.Bool("interrupted") == true && outcome != ToolTerms.Outcome.Denied) outcome = ToolTerms.Outcome.Cancelled;
            // The command goes on after this result, so nothing is known yet of how it ends.
            else if (!isError && (report?.Str("backgroundTaskId") is not null || body.StartsWith("Command running in background with ID: ", StringComparison.Ordinal)))
                outcome = ToolTerms.Outcome.Unknown;
        }

        if (report is { IsObject: true } shape) Describe(tool, shape, isError, details);
        return (outcome, details);
    }

    static string Failure(string body, JsonElement? report) =>
        report is { IsString: true } said && said.GetString() == "User rejected tool use" || body.StartsWith(Rejected, StringComparison.Ordinal) ? ToolTerms.Outcome.Denied
        : body.StartsWith("<tool_use_error>Cancelled: parallel tool call", StringComparison.Ordinal) ? ToolTerms.Outcome.Cancelled
        : ToolTerms.Outcome.Failed;

    static void Describe(string tool, JsonElement report, bool isError, ToolResultDetails details) {
        switch (tool) {
            case "Bash" or "PowerShell" when report.Obj("bashEditDiff") is { } edits:
                Apply(edits, details);
                break;
            case "Write" when !isError && report.Str("filePath") is { Length: > 0 } written:
                details.AppliedChanges = Changes(report.Str("type") == "create" ? ToolTerms.Change.Create : ToolTerms.Change.Write, written);
                break;
            case "Edit" or "MultiEdit" when !isError && report.Str("filePath") is { Length: > 0 } edited:
                details.AppliedChanges = Changes(ToolTerms.Change.Edit, edited);
                break;
            case "Read" when Count(report.Obj("file")?.Num("numLines")) is { } lines:
                details.Lines = lines;
                break;
            case "Grep":
                if (Count(report.Num("numLines")) is { } shown) details.Lines       = shown;
                if (Count(report.Num("numMatches")) is { } matched) details.Matches = matched;
                break;
            case "Glob":
                if (Count(report.Num("numFiles")) is { } files) details.Matches       = files;
                if (Count(report.Num("durationMs")) is { } globbed) details.DurationMs = globbed;
                if (report.Bool("truncated") is { } cut) details.OutputTruncated      = cut;
                break;
            case "WebFetch" when Count(report.Num("durationMs")) is { } fetched:
                details.DurationMs = fetched;
                break;
            case "Task" or "Agent" when Count(report.Num("totalDurationMs")) is { } worked:
                details.DurationMs = worked;
                break;
        }
    }

    /// Claude Code compares the worktree around a command. `unavailable` is a comparison it did not make, and no file
    /// listed may only mean it found nothing worth comparing, so neither says that nothing changed.
    static void Apply(JsonElement edits, ToolResultDetails details) {
        if (edits.Bool("unavailable") == true || edits.Arr("files") is not { } files) return;

        var changes = new ToolFileChanges();
        foreach (var file in files.EnumerateArray())
            if (file.Str("filePath") is { Length: > 0 } path) changes.Items.Add(ToolOperations.FileChange(ToolTerms.Change.Edit, path));

        if (changes.Items.Count == 0) return;

        details.AppliedChanges = changes;
        if (edits.Num("moreFiles") is > 0) details.Partial = true;
    }

    static ToolFileChanges Changes(string op, string path) => new() { Items = { ToolOperations.FileChange(op, path) } };

    static uint? Count(long? value) => value is >= 0 and <= uint.MaxValue ? (uint)value.Value : null;

    [GeneratedRegex(@"\AExit code (-?[0-9]{1,9})(?:\n|\z)")]
    private static partial Regex ExitCode();
}
