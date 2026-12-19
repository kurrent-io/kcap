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

        // A script still running has no outcome, whatever its record's status says of the call; a later `wait` gets the rest.
        if (tool is "exec" or "wait") return (Script(output) ?? ToolTerms.Outcome.Unknown, null);

        return Outcome(tool, ExitCode(output), null) ?? (status switch {
            "completed" => ToolTerms.Outcome.Succeeded,
            "failed"    => ToolTerms.Outcome.Failed,
            _           => ToolTerms.Outcome.Unknown,
        }, null);
    }

    /// Kept for an output whose tool is not known yet; null when nothing above it reads as a header.
    public static CodexHeader? Read(string output, DateTimeOffset at, string? recordTimestamp) =>
        (ExitCode(output), Script(output)) is var (exit, script) && (exit is not null || script is not null) ? new(exit, script, at, recordTimestamp) : null;

    /// What the header says once the tool is known, as a correction of the output's result; null when that tool writes none.
    public static ToolResultAmended? Amendment(string tool, CodexHeader header) =>
        Outcome(tool, header.ExitCode, header.Script) is var (outcome, details) ? new() { Outcome = outcome, Details = details } : null;

    /// Null when the tool's outputs have no such header, or it does not say.
    static (string Outcome, ToolResultDetails? Details)? Outcome(string? tool, int? exitCode, string? script) => tool switch {
        "exec" or "wait" when script is not null => (script, null),
        "shell" or "shell_command" or "exec_command" or "local_shell" or "container.exec" or "write_stdin" when exitCode is { } exit
            => (exit == 0 ? ToolTerms.Outcome.Succeeded : ToolTerms.Outcome.Failed, new() { ExitCode = exit }),
        _ => null,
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
