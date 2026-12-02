using System.Globalization;
using System.Text.Json;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

internal static class LanguageServerCalls {
    public static async Task<bool> GetAuthStatusAsync(this ILanguageServerClient client, CancellationToken ct) {
        var reply = await client.CallAsync("GetAuthStatus", Empty, ct);

        return reply.TryGetProperty("authResult", out var auth)
         && auth.ValueKind == JsonValueKind.Object
         && auth.TryGetProperty("hasValidAuth", out var valid)
         && valid.ValueKind == JsonValueKind.True;
    }

    public static async Task<IReadOnlyList<(string Label, string ModelId)>> GetModelCatalogAsync(
            this ILanguageServerClient client,
            CancellationToken          ct
        ) {
        var reply  = await client.CallAsync("GetCascadeModelConfigData", Empty, ct);
        var models = new List<(string, string)>();

        if (!reply.TryGetProperty("clientModelConfigs", out var configs) || configs.ValueKind != JsonValueKind.Array)
            return models;

        foreach (var config in configs.EnumerateArray()) {
            var label = StringAt(config, "label");
            var model = config.TryGetProperty("modelOrAlias", out var alias) ? StringAt(alias, "model") : null;

            if (!string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(model)) models.Add((label, model));
        }

        return models;
    }

    /// <summary>The model the engine picks when none is requested, or null when it names none.</summary>
    public static async Task<string?> GetDefaultModelIdAsync(this ILanguageServerClient client, CancellationToken ct) {
        var reply = await client.CallAsync("GetCascadeModelConfigData", Empty, ct);

        return reply.ValueKind == JsonValueKind.Object
         && reply.TryGetProperty("defaultOverrideModelConfig", out var config)
         && config.ValueKind == JsonValueKind.Object
         && config.TryGetProperty("modelOrAlias", out var alias)
            ? StringAt(alias, "model")
            : null;
    }

    /// <summary>A server counts only once its tools are listed: a registered server with none is still connecting.</summary>
    public static async Task<IReadOnlySet<string>> GetMcpServersWithToolsAsync(
            this ILanguageServerClient client,
            CancellationToken          ct
        ) {
        var reply   = await client.CallAsync("GetMcpServerStates", Empty, ct);
        var servers = new HashSet<string>(StringComparer.Ordinal);

        if (!reply.TryGetProperty("states", out var states) || states.ValueKind != JsonValueKind.Array) return servers;

        foreach (var state in states.EnumerateArray()) {
            var hasTools = state.TryGetProperty("tools", out var tools)
             && tools.ValueKind == JsonValueKind.Array
             && tools.GetArrayLength() > 0;
            var name = state.TryGetProperty("spec", out var spec) ? StringAt(spec, "serverName") : null;

            if (hasTools && !string.IsNullOrEmpty(name)) servers.Add(name);
        }

        return servers;
    }

    public static async Task<string> StartCascadeAsync(
            this ILanguageServerClient client,
            string                     workspaceUri,
            CancellationToken          ct
        ) {
        var reply = await client.CallAsync(
            "StartCascade",
            Build(w => {
                w.WriteString("source", "CORTEX_TRAJECTORY_SOURCE_SDK");
                w.WriteStartArray("workspaceUris");
                w.WriteStringValue(workspaceUri);
                w.WriteEndArray();
            }),
            ct
        );

        return StringAt(reply, "cascadeId")
         ?? throw new LanguageServerRpcException("StartCascade", 200, reply.GetRawText());
    }

    public static Task SendAsync(
            this ILanguageServerClient client,
            string                     cascadeId,
            string                     text,
            string                     modelId,
            CancellationToken          ct
        ) =>
        client.CallAsync(
            "SendUserCascadeMessage",
            Build(w => {
                w.WriteString("cascadeId", cascadeId);
                w.WriteStartArray("items");
                w.WriteStartObject();
                w.WriteString("text", text);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteStartObject("cascadeConfig");
                w.WriteStartObject("plannerConfig");
                w.WriteStartObject("requestedModel");
                w.WriteString("model", modelId);
                w.WriteEndObject();
                w.WriteEndObject();
                w.WriteEndObject();
            }),
            ct
        );

    /// <summary>The cascade's whole trajectory; a cascade the engine cannot load throws.</summary>
    public static async Task<JsonElement> GetTrajectoryAsync(this ILanguageServerClient client, string cascadeId, CancellationToken ct) {
        var reply = await client.CallAsync(
            "GetCascadeTrajectory",
            Build(w => w.WriteString("cascadeId", cascadeId)),
            ct
        );

        if ((reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("trajectory", out var t) ? StringAt(t, "trajectoryId") : null) is null)
            throw new LanguageServerRpcException("GetCascadeTrajectory", 200, reply.GetRawText());

        return reply;
    }

    /// <summary>Whether the engine took a message: the cascade holds a user input with this text created at or after
    /// <paramref name="since"/>. A running cascade proves nothing, since the engine also starts runs of its own.</summary>
    public static async Task<bool> TookMessageAsync(
            this ILanguageServerClient client,
            string                     cascadeId,
            string                     text,
            DateTimeOffset             since,
            CancellationToken          ct
        ) {
        var reply = await client.GetTrajectoryAsync(cascadeId, ct);

        if (!reply.GetProperty("trajectory").TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) return false;

        foreach (var step in steps.EnumerateArray()) {
            if (StringAt(step, "type") != "CORTEX_STEP_TYPE_USER_INPUT") continue;
            if (!step.TryGetProperty("metadata", out var metadata)
             || !DateTimeOffset.TryParse(StringAt(metadata, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created)
             || created < since) continue;
            if (!step.TryGetProperty("userInput", out var input) || !input.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;

            if (string.Concat(items.EnumerateArray().Select(item => StringAt(item, "text"))) == text) return true;
        }

        return false;
    }

    public static async Task<string> GetTrajectoryIdAsync(this ILanguageServerClient client, string cascadeId, CancellationToken ct) =>
        StringAt((await client.GetTrajectoryAsync(cascadeId, ct)).GetProperty("trajectory"), "trajectoryId")!;

    public static async Task AnswerPermissionAsync(
            this ILanguageServerClient client,
            string                     cascadeId,
            uint                       stepIndex,
            bool                       allow,
            string?                    denyInstruction,
            CancellationToken          ct
        ) {
        var trajectoryId = await client.GetTrajectoryIdAsync(cascadeId, ct);

        await client.CallAsync(
            "HandleCascadeUserInteraction",
            Build(w => {
                w.WriteString("cascadeId", cascadeId);
                w.WriteStartObject("interaction");
                w.WriteString("trajectoryId", trajectoryId);
                w.WriteNumber("stepIndex", stepIndex);
                w.WriteStartObject("permission");
                w.WriteBoolean("allow", allow);

                if (denyInstruction is not null) w.WriteString("userDenyInstruction", denyInstruction);

                w.WriteEndObject();
                w.WriteEndObject();
            }),
            ct
        );
    }

    public static Task CancelAsync(this ILanguageServerClient client, string cascadeId, CancellationToken ct) =>
        client.CallAsync(
            "CancelCascadeInvocation",
            Build(w => {
                w.WriteString("cascadeId", cascadeId);
                w.WriteBoolean("killBackgroundTasks", true);
            }),
            ct
        );

    static readonly JsonElement Empty = JsonElement.Parse("{}");

    static string? StringAt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
     && element.TryGetProperty(name, out var value)
     && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    static JsonElement Build(Action<Utf8JsonWriter> write) {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.ToArray());

        return doc.RootElement.Clone();
    }
}
