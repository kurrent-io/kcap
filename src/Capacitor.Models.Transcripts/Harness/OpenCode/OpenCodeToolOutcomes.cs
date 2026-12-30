using System.Text.Json;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.OpenCode;

/// How an OpenCode tool part, or a command the user ran, says it ended.
static class OpenCodeToolOutcomes {
    public static (string Outcome, ToolResultDetails Details) OfTool(JsonElement state, string output) {
        var metadata = state.Obj("metadata");
        var details  = Details(metadata?.Num("exit"), metadata?.Bool("truncated"));

        // A shell tool that ran its command completed, whatever the command's own status was.
        if (state.Str("status") == "completed") return (details is { HasExitCode: true, ExitCode: not 0 } ? ToolTerms.Outcome.Failed : ToolTerms.Outcome.Succeeded, details);

        return (output switch {
            _ when Starts("The user rejected permission") || Starts("The user has specified a rule which prevents") => ToolTerms.Outcome.Denied,
            _ when Starts("Tool execution aborted")                                                                => ToolTerms.Outcome.Cancelled,
            _                                                                                                      => ToolTerms.Outcome.Failed,
        }, details);

        bool Starts(string phrase) => output.StartsWith(phrase, StringComparison.Ordinal);
    }

    public static (string Outcome, ToolResultDetails Details) OfShell(JsonElement message) {
        var details = Details(message.Num("exit"), message.Obj("output")?.Bool("truncated"));
        return (message.Str("status") switch {
            "killed"                                          => ToolTerms.Outcome.Cancelled,
            "exited" when details is { HasExitCode: false }   => ToolTerms.Outcome.Unknown,
            "exited" when details.ExitCode == 0               => ToolTerms.Outcome.Succeeded,
            _                                                 => ToolTerms.Outcome.Failed,
        }, details);
    }

    static ToolResultDetails Details(long? exit, bool? truncated) {
        var details = new ToolResultDetails();
        if (exit is >= int.MinValue and <= int.MaxValue and var code) details.ExitCode = (int)code;
        if (truncated is { } cut) details.OutputTruncated                              = cut;
        return details;
    }
}
