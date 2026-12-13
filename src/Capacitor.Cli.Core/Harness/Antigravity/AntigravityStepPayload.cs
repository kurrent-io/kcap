namespace Capacitor.Cli.Core.Harness.Antigravity;

/// <summary>
/// Decoder for an <c>agy</c> conversation's <c>steps.step_payload</c> blob. Field numbers are pinned against agy 1.5
/// tool steps: field <c>140</c> is the tool step, its field <c>2</c> the result, and that result's field <c>1</c> the
/// text the model was given: for <c>read_file</c> the content read, under agy's <c>Showing lines a-b of n</c> header
/// and with each line numbered, and for <c>search_web</c> the summary of what it found.
/// </summary>
public static class AntigravityStepPayload {
    const int FieldToolStep   = 140;
    const int FieldToolResult = 2;
    const int FieldResultText = 1;

    /// <summary>Null when the step holds no result text yet, or the blob is malformed.</summary>
    public static string? ToolResultText(ReadOnlySpan<byte> payload) =>
        AntigravityProtobuf.FindString(payload, FieldToolStep, FieldToolResult, FieldResultText);
}
