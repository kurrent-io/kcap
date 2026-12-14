using System.Text.Json.Nodes;

namespace Capacitor.Cli.Ide;

/// <summary>A handler's result, and what to send once that result is on the wire.</summary>
/// <param name="Then">Runs after the result is written and before the next request is read, so what it sends
/// follows the reply. Skipped when the peer is gone.</param>
/// <param name="Current">Asked at the point the reply takes its place among the notifications; false answers the request
/// again, so a reply built for a state a notification has since replaced never follows that notification.</param>
internal sealed record IdeReply(JsonNode? Result, Func<Task>? Then = null, Func<bool>? Current = null);
