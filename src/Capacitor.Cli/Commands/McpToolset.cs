using System.Text.Json.Nodes;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Commands;

/// <summary>Related tools and the settings that apply to them alone. <see cref="McpServerHost"/> serves any number of
/// them from one process.</summary>
/// <param name="Name">Unique within a server; names the toolset in diagnostics.</param>
/// <param name="Call">Answers a <c>tools/call</c> for one of <paramref name="Tools"/>.</param>
sealed record McpToolset(string Name, IReadOnlyList<McpTool> Tools, Func<JsonNode, JsonObject, Task<string>> Call) {
    public string? Instructions { get; init; }

    /// <summary>See <see cref="McpStdioLoop.RunAsync"/>'s <c>orderKey</c>. A key orders calls within this toolset only.</summary>
    public Func<JsonObject, string?>? OrderKey { get; init; }

    /// <summary>Whether the server offers these tools, null when it always does. Asked once, by the first request that
    /// depends on the answer.</summary>
    public Func<Task<bool>>? IsOffered { get; init; }

    /// <summary>What <see cref="Call"/> holds open; <see cref="McpServerHost.ServeAsync"/> disposes it once serving ends.</summary>
    public IDisposable? Resource { get; init; }

    /// <summary>Tools that reach the kcap server with the session's client, created by the first call.</summary>
    /// <param name="configureClient">Applied once to that client.</param>
    public static McpToolset Http(string name, IReadOnlyList<McpTool> tools, McpHostServices services, McpToolHandler handle,
            Action<HttpClient>? configureClient = null) {
        var baseUrl = services.Profiles.Resolution.ServerUrl!;
        var urlOk   = HttpClientExtensions.IsAcceptableUrl(baseUrl);

        var sessionClient = new OnDemand<HttpClient>(async () => {
            var created = await services.Http.ForSessionAsync();
            configureClient?.Invoke(created);
            return created;
        });

        return new(name, tools, CallAsync) { Resource = sessionClient };

        async Task<string> CallAsync(JsonNode id, JsonObject request) {
            if (!urlOk) return McpResponses.ToolResult(id, HttpClientExtensions.SchemeMissingHint, isError: true);

            try {
                return await handle(id, request, await sessionClient.GetAsync(), baseUrl);
            } catch (Exception ex) {
                return await UnexpectedErrorAsync(name, id, ex);
            }
        }
    }

    /// <summary>Answers a call whose handler threw. The detail goes to stderr only: an IO error's message can carry
    /// local paths.</summary>
    internal static async Task<string> UnexpectedErrorAsync(string toolset, JsonNode id, Exception ex) {
        await McpStdioLoop.LogAsync($"kcap mcp: unexpected error in the {toolset} toolset handling tools/call: {ex}");
        return McpResponses.ToolResult(id, "Error: internal error handling the request.", isError: true);
    }
}
