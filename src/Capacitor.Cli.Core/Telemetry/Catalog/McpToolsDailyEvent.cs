using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Day">The UTC day the calls were made; the event is stamped at its last second.</param>
/// <param name="P50">The bucket holding the median call.</param>
public sealed record McpToolsDailyEvent(DateOnly Day, string Server, string Tool, int Calls, int Errors, DurationBucket P50)
    : ITelemetryEvent {
    public const int MaxCount = 1_000_000;

    public static readonly EventSpec Spec = new(
        "mcp_tools_daily",
        Question: "Which kcap MCP tools do agents use, and which fail?",
        Sources: "cli",
        Fires: "Once per device, server and tool per UTC day, sent by the next kcap run.",
        MustNotFire: "Per call.",
        Properties: [
            new("server", PropertyKind.Enum, [.. McpServerTools.Servers, "other"], Description: "The kcap MCP server."),
            new("tool", PropertyKind.Enum, [.. McpServerTools.Tools, "other"], Description: "The tool called."),
            new("calls", PropertyKind.Int, Min: 0, Max: MaxCount, Description: "Calls that day, capped at the maximum."),
            new("errors", PropertyKind.Int, Min: 0, Max: MaxCount, Description: "Calls that returned an error."),
            CatalogProperties.Duration("The duration bucket holding the median call.", "p50_bucket"),
        ],
        Volume: "One per tool used per day",
        ReadBy: "MCP tool usage");

    public string Name => Spec.Name;

    public DateTimeOffset Timestamp => new(Day.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);

    public JsonObject Properties() => new() {
        ["server"]     = Server,
        ["tool"]       = Tool,
        ["calls"]      = Math.Clamp(Calls, 0, MaxCount),
        ["errors"]     = Math.Clamp(Errors, 0, MaxCount),
        ["p50_bucket"] = P50.Wire(),
    };
}
