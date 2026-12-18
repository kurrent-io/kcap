using System.Text.Json.Serialization;
using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Recording.History;

/// <summary>Why a source's history stands still, and where. It names the trouble and never what a line said.</summary>
/// <param name="Line">The first line history does not hold; null when the source was never opened.</param>
public sealed record HistoryBlock(
        [property: JsonPropertyName("vendor")] string Vendor,
        [property: JsonPropertyName("session_id")] string SessionId,
        [property: JsonPropertyName("agent_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId,
        [property: JsonPropertyName("reason")] HistoryBlockReason Reason,
        [property: JsonPropertyName("line"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Line,
        [property: JsonPropertyName("detail")] string Detail,
        [property: JsonPropertyName("since")] DateTimeOffset Since);
