using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>Codex rollout lines whose message and the usage after it close one import batch and open the next.</summary>
static class CodexBatchBoundary {
    /// <summary>The message's line, the last of the first batch.</summary>
    public const int MessageLine = TranscriptBatchBuffer.MaxLines - 1;

    public const string Message =
        """{"timestamp":"2026-05-07T15:51:02.000Z","type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}}""";

    public const string Usage =
        """{"timestamp":"2026-05-07T15:51:03.000Z","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":7,"reasoning_output_tokens":3},"model_context_window":258400}}}""";

    /// <summary><paramref name="head"/>, user messages up to the message's line, the message, then its usage.</summary>
    public static string[] Rollout(params string[] head) => [
        .. head,
        .. Enumerable.Range(0, MessageLine - head.Length).Select(n =>
            $$$"""{"timestamp":"2026-05-07T15:51:01.000Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"more {{{n}}}"}]}}"""),
        Message,
        Usage,
    ];
}
