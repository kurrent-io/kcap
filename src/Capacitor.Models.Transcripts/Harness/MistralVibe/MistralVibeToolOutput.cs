using System.Text.Json;

namespace Capacitor.Models.Transcripts.Harness.MistralVibe;

/// <summary>The <c>output</c> of a tool call Vibe reports as completed: the same object in its stored transcript and in
/// the <c>rawOutput</c> of its ACP updates.</summary>
public static class MistralVibeToolOutput {
    /// <summary>Vibe completes a shell command that ran whatever it exited with, so its exit code is what tells a failure.</summary>
    public static bool ShellFailed(JsonElement? output) =>
        output?.Obj("structured_content") is { } shell
     && (shell.Num("returncode") is not (null or 0) || shell.Bool("timed_out") == true);
}
