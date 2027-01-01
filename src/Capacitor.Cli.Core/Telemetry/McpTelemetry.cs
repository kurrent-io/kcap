using System.Collections.Frozen;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// Tool use for one kcap MCP server process: calls are counted in a <see cref="McpUsageLedger"/> saved when the
/// session ends, and the past days' rollups are sent when it starts. Tool arguments are never recorded.
/// </summary>
public sealed class McpTelemetry : IAsyncDisposable {
    /// <summary>How often pending calls reach disk: a killed server runs no exit handler.</summary>
    public static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(5);

    readonly CliTelemetry    _telemetry;
    readonly ITimer?         _saver;
    readonly EventHandler    _closeOnExit;

    // Empty while nothing may be recorded.
    readonly IReadOnlyList<(IReadOnlySet<string> Tools, McpUsageLedger Ledger)> _ledgers = [];

    /// <param name="declaredTools">The server's own tools; a call to any other name is counted as <c>other</c>.</param>
    public McpTelemetry(CliTelemetry telemetry, ConfigRoot config, string server, IReadOnlySet<string> declaredTools, TimeProvider time)
        : this(telemetry, config, new Dictionary<string, IReadOnlySet<string>> { [server] = declaredTools }, time) { }

    /// <param name="toolsByServer">The tools counted under each server's name. With several, a call to a tool none of them
    /// has is counted under the server <c>other</c>.</param>
    public McpTelemetry(CliTelemetry telemetry, ConfigRoot config, IReadOnlyDictionary<string, IReadOnlySet<string>> toolsByServer, TimeProvider time) {
        _telemetry = telemetry;

        if (Live(telemetry)) {
            var counted = toolsByServer.Select(s => (Server: s.Key, Tools: s.Value));
            if (toolsByServer.Count > 1) counted = counted.Append(("other", FrozenSet<string>.Empty));

            _ledgers = [.. counted.Select(s =>
                (s.Tools, new McpUsageLedger(config, s.Server, s.Tools, time, telemetry.Endpoint, telemetry.Org, telemetry.Edition)))];
            _saver = time.CreateTimer(_ => Save(), null, SaveEvery, SaveEvery);
            SendDue(telemetry, config, time);
        }

        // A signalled server is still parked in its read when the runtime exits, so disposal never runs.
        _closeOnExit = (_, _) => Close().GetAwaiter().GetResult();
        AppDomain.CurrentDomain.ProcessExit += _closeOnExit;
    }

    public async ValueTask DisposeAsync() {
        AppDomain.CurrentDomain.ProcessExit -= _closeOnExit;
        if (_saver is not null) await _saver.DisposeAsync();

        await Close();
    }

    public void ToolCalled(string tool, bool ok, TimeSpan duration) {
        if (_ledgers.Count == 0) return;

        var owner = _ledgers.FirstOrDefault(l => l.Tools.Contains(tool), _ledgers[^1]);
        owner.Ledger.Record(tool, ok, duration);
    }

    void Save() {
        foreach (var (_, ledger) in _ledgers) ledger.Save();
    }

    /// <summary>Captures every due rollup saved for <paramref name="telemetry"/>'s endpoint, when it is live, each under
    /// the org and edition it was recorded under, and starts a flush: the files are already gone, and a long-lived
    /// command would otherwise hold them until it exits.</summary>
    /// <returns>How many it captured.</returns>
    public static int SendDue(CliTelemetry telemetry, ConfigRoot config, TimeProvider time) {
        try {
            if (!Live(telemetry)) return 0;

            var due = McpUsageLedger.TakeDue(config, telemetry.Endpoint, time.GetUtcNow());
            foreach (var r in due) telemetry.Capture(r.Event, r.Event.Timestamp, r.Org, r.Edition);
            if (due.Count > 0) _ = telemetry.FlushAndClose();

            return due.Count;
        } catch {
            return 0;
        }
    }

    // A run still waiting on a usage-data choice may discard what it holds, so it neither records nor takes.
    static bool Live(CliTelemetry telemetry) => telemetry is { Enabled: true, AwaitingChoice: false };

    async Task Close() {
        Save();
        await _telemetry.FlushAndClose();
    }

    /// <summary>The tool a <c>tools/call</c> names, or <c>unknown</c>; read before the server's own dispatch guards
    /// the request, so it must never throw.</summary>
    internal static string SafeToolName(JsonObject request) {
        try {
            return request["params"]?["name"]?.GetValue<string>() ?? "unknown";
        } catch {
            return "unknown";
        }
    }

    /// <summary>
    /// Every kcap MCP server answers a failed tool call with <c>{"result":{...,"isError":true}}</c> rather than
    /// throwing, so this reads that flag. Anything other than an explicit <c>true</c> counts as success.
    /// </summary>
    internal static bool ResponseOk(string responseJson) {
        try {
            return JsonNode.Parse(responseJson)?["result"]?["isError"]?.GetValue<bool>() != true;
        } catch {
            return true;
        }
    }
}
