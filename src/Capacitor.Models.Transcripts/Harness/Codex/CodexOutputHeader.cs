using System.Globalization;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// The lines Codex writes above a tool's own output, up to the one that reads `Output:`. Nothing below that line is
/// Codex's, so text there that looks like one of these says nothing.
static class CodexOutputHeader {
    const int MaxLines = 8;

    /// What an output's own text, and a status recorded with it, say about how the call ended.
    public static (string Outcome, ToolResultDetails? Details) Outcome(string? tool, string output, string? status) {
        if (output.StartsWith("aborted by user after ", StringComparison.Ordinal) && !output.Contains('\n')) return (ToolTerms.Outcome.Cancelled, null);
        if (output is "exec command rejected by user" or "patch rejected by user") return (ToolTerms.Outcome.Denied, null);

        return Outcome(tool, ExitCode(output), Script(output), status);
    }

    /// Kept for an output whose tool is not known yet; null when nothing about it can say how the call ended.
    public static CodexHeader? Read(string output, string? status, DateTimeOffset at, string? recordTimestamp) =>
        (ExitCode(output), Script(output)) is var (exit, script) && (exit is not null || script is not null || status is not null)
            ? new(exit, script, at, recordTimestamp, status) : null;

    /// What the header says once the tool is known, as a correction of the output's result; null when it adds nothing.
    public static ToolResultAmended? Amendment(string tool, CodexHeader header) {
        var (outcome, details) = Outcome(tool, header.ExitCode, header.Script, header.Status);
        return outcome == Outcome(null, header.ExitCode, header.Script, header.Status).Outcome && details is null ? null : new() { Outcome = outcome, Details = details };
    }

    /// <param name="tool">Null when not known. Only what is true of every tool is said then, so that a correction never has
    /// to take an outcome back.</param>
    static (string Outcome, ToolResultDetails? Details) Outcome(string? tool, int? exitCode, string? script, string? status) => tool switch {
        "exec" or "wait" when script is not null => (script, null),
        "shell" or "shell_command" or "exec_command" or "local_shell" or "container.exec" or "write_stdin" when exitCode is { } exit
            => (exit == 0 ? ToolTerms.Outcome.Succeeded : ToolTerms.Outcome.Failed, new() { ExitCode = exit }),
        // A script says itself how it ended, but the line may be another tool's own text.
        null when script == ToolTerms.Outcome.Succeeded => (ToolTerms.Outcome.Unknown, null),
        _ when status == "failed" => (ToolTerms.Outcome.Failed, null),
        // A script's call completes while the script still runs; a later `wait` gets the rest.
        not (null or "exec" or "wait") when status == "completed" => (ToolTerms.Outcome.Succeeded, null),
        _ => (ToolTerms.Outcome.Unknown, null),
    };

    /// Null when the header does not say, as while the command still runs.
    static int? ExitCode(string output) {
        foreach (var line in Lines(output))
            if ((After(line, "Process exited with code ") ?? After(line, "Exit code: ")) is { } code
             && int.TryParse(code, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exit)) return exit;

        return null;
    }

    static string? Script(string output) => Lines(output).FirstOrDefault() switch {
        "Script completed" => ToolTerms.Outcome.Succeeded,
        "Script failed"    => ToolTerms.Outcome.Failed,
        _                  => null,
    };

    /// None at all unless the header is closed.
    static List<string> Lines(string output) {
        var lines = new List<string>();
        foreach (var line in output.AsSpan().EnumerateLines()) {
            if (line.SequenceEqual("Output:")) return lines;
            if (lines.Count == MaxLines) break;
            lines.Add(line.ToString());
        }

        return [];
    }

    static string? After(string line, string prefix) => line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..] : null;
}
