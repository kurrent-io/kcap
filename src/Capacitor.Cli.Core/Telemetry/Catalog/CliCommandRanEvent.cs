using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Command">A verb from <see cref="CommandEvents"/>, or <c>unknown</c>.</param>
/// <param name="Subcommand">Null when the verb has none or the token is not a known literal.</param>
public sealed record CliCommandRanEvent(
        string Command, string? Subcommand, EventResult Result, int ExitCode, DurationBucket Duration)
    : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "cli_command_ran",
        Question: "Which commands are used, by version and OS, and which fail?",
        Sources: "cli",
        Fires: "A reportable command exits.",
        MustNotFire: "For hooks, `watch`, MCP servers or anything the desktop app spawns.",
        Properties: [
            new("command", PropertyKind.Enum, [.. CommandEvents.Verbs, "unknown", "other"], Description: "The command's verb."),
            new("subcommand", PropertyKind.Enum, [.. CommandEvents.AllSubcommands, "other"], Description: "The subcommand, for verbs that take a fixed one."),
            CatalogProperties.Result("Exit 0 is `success`, 130 `cancelled`, anything else `error`."),
            new("exit_code", PropertyKind.Int, Min: 0, Max: 255, Description: "The process exit code."),
            CatalogProperties.Duration("How long the command ran."),
        ],
        Volume: "5–30 per device per day; a dashboard check flags devices over 50",
        ReadBy: "Command usage by version and OS");

    public string Name => Spec.Name;

    public static EventResult ResultOf(int exitCode) => exitCode switch {
        0   => EventResult.Success,
        130 => EventResult.Cancelled,
        _   => EventResult.Error,
    };

    public JsonObject Properties() {
        var props = new JsonObject {
            ["command"]         = Command,
            ["result"]          = Result.Wire(),
            ["exit_code"]       = ExitCode,
            ["duration_bucket"] = Duration.Wire(),
        };
        if (Subcommand is not null) props["subcommand"] = Subcommand;
        return props;
    }
}
