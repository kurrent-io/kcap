using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Commands;

/// <summary>Runs a kcap MCP server over stdio that serves one or more toolsets.</summary>
static class McpServerHost {
    /// <param name="serverName">The <c>serverInfo</c> name.</param>
    /// <param name="logLabel">Follows <c>kcap mcp</c> in diagnostics.</param>
    /// <param name="readOnly">Serves only the tools annotated as read-only.</param>
    public static async Task<int> RunAsync(
            string serverName, string logLabel, IReadOnlyList<McpToolset> toolsets, McpHostServices services, bool readOnly = false) {
        var (config, profiles, tokens, _, startup, time) = services;

        // Best-effort, and recorded even when the read throws: a stale token on disk must never block the server
        // from starting, and "could not tell" belongs with "not logged in".
        var loggedIn = false;
        try { loggedIn = await tokens.LoadForProfileAsync(profiles.Name) is not null; } catch { /* ignored */ }

        var telemetry = StartTelemetry(startup, config, time, loggedIn);

        await using var mcp = new McpTelemetry(
            telemetry, config, ToolsByTelemetryServer(toolsets), time);

        await using var stdin  = Console.OpenStandardInput();
        await using var stdout = Console.OpenStandardOutput();
        using var       reader = new StreamReader(stdin, Encoding.UTF8);
        await using var writer = new StreamWriter(stdout, new UTF8Encoding(false));
        writer.AutoFlush = true;

        await ServeAsync(reader, writer, serverName, logLabel, toolsets, readOnly, time, mcp.ToolCalled);

        return 0;
    }

    /// <summary>Calls are counted under the name each toolset has as a server of its own, so the figures do not depend on which toolsets
    /// share a process.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> ToolsByTelemetryServer(IReadOnlyList<McpToolset> toolsets) =>
        toolsets.ToDictionary(t => $"kcap-{t.Name}", IReadOnlySet<string> (t) => t.Tools.Select(tool => tool.Name).ToHashSet());

    internal static CliTelemetry StartTelemetry(
            TelemetryStartup startup, ConfigRoot config, TimeProvider time, bool loggedIn, Func<ITelemetrySink>? sink = null) {
        // The top-level "mcp" command is denylisted; the reportable "mcp-server" is what lets tool use leave.
        var server    = startup with { Command = "mcp-server" };
        var telemetry = sink is null ? CliTelemetry.Start(server, config, time) : CliTelemetry.Start(server, config, time, sink);
        telemetry.AddSharedProperty("logged_in", loggedIn);

        return telemetry;
    }

    /// <param name="toolCalled">Told each call's tool, whether it succeeded, and how long it took.</param>
    /// <exception cref="ArgumentException">Two toolsets share a name or declare the same tool.</exception>
    internal static async Task ServeAsync(
            TextReader reader, TextWriter writer, string serverName, string logLabel, IReadOnlyList<McpToolset> toolsets,
            bool readOnly, TimeProvider time, Action<string, bool, TimeSpan>? toolCalled = null) {
        var declared = toolsets.SelectMany(set => set.Tools, (set, tool) => (Set: set, Tool: tool)).ToDictionary(d => d.Tool.Name);
        var offers   = toolsets.ToDictionary(t => t.Name, t => new Lazy<Task<bool>>(() => IsOfferedAsync(t)));

        // Instructions tell an agent to use the tools that write, so a toolset that has any goes without them when read-only.
        var instructions = string.Join(' ', toolsets.Where(t => t.Tools.All(Serves)).Select(t => t.Instructions).OfType<string>());
        McpTool[] served = [.. declared.Values.Select(d => d.Tool).Where(Serves)];

        try {
            await McpStdioLoop.RunAsync(reader, writer, served, TimedCallAsync, AnswerAsync, logLabel, OrderKey);
        } finally {
            foreach (var toolset in toolsets) toolset.Resource?.Dispose();
        }

        bool Serves(McpTool tool) => !readOnly || tool.Annotations.ReadOnlyHint is true;

        // A lone toolset answers every call, so it words its own refusal of a tool it does not know.
        McpToolset? OwnerOf(string? name) =>
            name is not null && declared.TryGetValue(name, out var d) ? d.Set
            : !readOnly && toolsets is [var only] ? only
            : null;

        string? OrderKey(JsonObject request) =>
            OwnerOf(ToolName(request)) is { OrderKey: { } orderKey } owner && orderKey(request) is { } key ? $"{owner.Name}:{key}" : null;

        async Task<string> CallAsync(JsonNode id, JsonObject request) {
            var name = ToolName(request);

            if (name is not null && declared.TryGetValue(name, out var d) && !Serves(d.Tool))
                return McpResponses.ToolResult(id, $"`{name}` is not available: this server is read-only.", isError: true);

            if (name is not null && KcapMcpReplacements.RenamedTools.TryGetValue(name, out var renamed) && !declared.ContainsKey(name) && declared.ContainsKey(renamed))
                return McpResponses.ToolResult(id, $"`{name}` is now `{renamed}`.", isError: true);

            if (OwnerOf(name) is { } owner && await offers[owner.Name].Value) return await owner.Call(id, request);

            return name is null
                ? McpResponses.Error(id, -32602, "Missing params.name")
                : McpResponses.ToolResult(id, $"Error: Unknown tool: {name}", isError: true);
        }

        async Task<string> TimedCallAsync(JsonNode id, JsonObject request) {
            var start = time.GetTimestamp();
            var ok    = false;

            try {
                var response = await CallAsync(id, request);
                ok = McpTelemetry.ResponseOk(response);
                return response;
            } finally {
                toolCalled?.Invoke(McpTelemetry.SafeToolName(request), ok, time.GetElapsedTime(start));
            }
        }

        async Task<string> ToolsListAsync(JsonNode id) {
            var tools = new List<McpTool>();
            foreach (var toolset in toolsets)
                if (await offers[toolset.Name].Value) tools.AddRange(toolset.Tools.Where(Serves));

            return McpResponses.ToolsList(id, [.. tools]);
        }

        Task<string> AnswerAsync(JsonNode id, string method, JsonObject request) => method switch {
            "initialize" => Task.FromResult(McpResponses.Initialize(id, request, serverName, instructions.Length > 0 ? instructions : null)),
            "tools/list" => ToolsListAsync(id),
            _            => Task.FromResult(McpProtocol.TryHandleStandardMethod(method, id)
                                            ?? McpResponses.Error(id, -32601, $"Method not found: {method}"))
        };
    }

    /// <summary>A check that throws leaves out its own toolset, not the list the others are on.</summary>
    static async Task<bool> IsOfferedAsync(McpToolset toolset) {
        try {
            return toolset.IsOffered is not { } isOffered || await isOffered();
        } catch (Exception ex) {
            await McpStdioLoop.LogAsync($"kcap mcp: could not tell whether the {toolset.Name} toolset is offered, so it is left out: {ex}");
            return false;
        }
    }

    /// <summary>The tool a <c>tools/call</c> names, null when it names none or repeats a key: a duplicated key
    /// surfaces on the first read of its object, and the call's own handler answers for it.</summary>
    static string? ToolName(JsonObject request) {
        try {
            return (request["params"] as JsonObject)?["name"] is JsonValue value && value.TryGetValue(out string? name) ? name : null;
        } catch (ArgumentException) {
            return null;
        }
    }
}
