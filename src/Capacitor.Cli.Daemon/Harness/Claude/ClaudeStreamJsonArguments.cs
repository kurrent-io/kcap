namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// The argv of an interactive stream-json launch. It carries the session and permission flags the PTY
/// launch passes for the same agent, and never the prompt: that goes over stdin as the first user turn.
/// </summary>
internal static class ClaudeStreamJsonArguments {
    public static IReadOnlyList<string> Build(
            string? resumeSessionId, string? pinnedSessionId, string? permissionMode, string? effort, string? model) {
        var args = new List<string> {
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--permission-prompt-tool", "stdio",
        };

        if (resumeSessionId is { Length: > 0 } resumeId) {
            // Transcript discovery records the id dashless. Claude reads anything but a dashed UUID as a
            // picker search term, so a dashless id is written back in the dashed form the CLI expects.
            args.Add("--resume");
            args.Add(Guid.TryParse(resumeId, out var resumeGuid) ? resumeGuid.ToString("D") : resumeId);
        } else if (pinnedSessionId is { Length: > 0 } pinnedId) {
            args.Add("--session-id");
            args.Add(pinnedId);
        }

        if (permissionMode is { Length: > 0 }) {
            args.Add("--permission-mode");
            args.Add(permissionMode);
        }

        if (!string.IsNullOrEmpty(effort)) {
            args.Add("--effort");
            args.Add(effort);
        }

        // "default" means the vendor's own configured default; the CLI has no model by that name.
        if (!string.IsNullOrEmpty(model) && !string.Equals(model, "default", StringComparison.OrdinalIgnoreCase)) {
            args.Add("--model");
            args.Add(model);
        }

        return args;
    }
}
