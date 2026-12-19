using System.Globalization;
using System.Text.RegularExpressions;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// How an Antigravity tool step ended. The transcript and the engine use the same status words, the engine with a prefix.
static partial class AntigravityToolOutcomes {
    public const string Done = "DONE", Error = "ERROR", Canceled = "CANCELED";

    /// Still running, or waiting to start or to be allowed: the step is written again when it ends.
    public static bool IsOpen(string? status) => status is "RUNNING" or "PENDING" or "WAITING" or "GENERATING";

    /// <param name="failed">The step says it failed in some other way, which one that is done can still do.</param>
    /// <param name="output">What a command printed; null for any other tool, whose text may only quote one.</param>
    public static (string Outcome, ToolResultDetails? Details) Of(string? status, bool failed, string? output) {
        var outcome = status switch {
            Canceled or "CANCELLED" => ToolTerms.Outcome.Cancelled,
            Error                   => ToolTerms.Outcome.Failed,
            _ when failed           => ToolTerms.Outcome.Failed,
            Done                    => ToolTerms.Outcome.Succeeded,
            _                       => ToolTerms.Outcome.Unknown,
        };

        return (outcome, ExitCode().Match(output ?? "") is { Success: true } exit
            && int.TryParse(exit.Groups[1].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? new() { ExitCode = code } : null);
    }

    [GeneratedRegex(@"\ACommand exited with code (-?[0-9]{1,10})\.", RegexOptions.CultureInvariant)]
    private static partial Regex ExitCode();
}
