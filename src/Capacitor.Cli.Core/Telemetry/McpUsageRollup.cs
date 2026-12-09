using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>One day's use of a tool, with the org and edition it was recorded under.</summary>
public sealed record McpUsageRollup(McpToolsDailyEvent Event, string? Org, TelemetryEdition Edition);
