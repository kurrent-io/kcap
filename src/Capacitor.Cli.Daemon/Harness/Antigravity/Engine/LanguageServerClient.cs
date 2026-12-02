using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

internal sealed class LanguageServerClient(HttpClient http, int port, string csrf) : ILanguageServerClient {
    const string CsrfHeader  = "x-codeium-csrf-token";
    const byte   EndOfStream = 0x02;

    public async Task<JsonElement> CallAsync(string method, JsonElement body, CancellationToken ct) {
        using var request = Build(method, "application/json", Encoding.UTF8.GetBytes(body.GetRawText()));
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode) throw new LanguageServerRpcException(method, (int)response.StatusCode, text);

        using var doc = JsonDocument.Parse(text);

        return doc.RootElement.Clone();
    }

    public async IAsyncEnumerable<JsonElement> StreamAsync(
            string                                     method,
            JsonElement                                body,
            [EnumeratorCancellation] CancellationToken ct
        ) {
        var json    = Encoding.UTF8.GetBytes(body.GetRawText());
        var payload = new byte[5 + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1, 4), json.Length);
        json.CopyTo(payload, 5);

        using var request  = Build(method, "application/connect+json", payload);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!response.IsSuccessStatusCode)
            throw new LanguageServerRpcException(method, (int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var header = new byte[5];

        while (await ReadHeaderAsync(stream, header, ct)) {
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));

            if (length < 0) throw new LanguageServerRpcException(method, (int)response.StatusCode, "Invalid envelope length");

            var frame = new byte[length];
            await stream.ReadExactlyAsync(frame, ct);

            using var doc = length == 0 ? JsonDocument.Parse("{}") : JsonDocument.Parse(frame);

            if ((header[0] & EndOfStream) == 0) {
                yield return doc.RootElement.Clone();

                continue;
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error))
                throw new LanguageServerRpcException(method, (int)response.StatusCode, error.GetRawText());

            yield break;
        }
    }

    /// <summary>False only on a clean end between envelopes; a stream cut mid-header throws.</summary>
    static async Task<bool> ReadHeaderAsync(Stream stream, byte[] header, CancellationToken ct) {
        var read = await stream.ReadAsync(header.AsMemory(0, 1), ct);

        if (read == 0) return false;

        await stream.ReadExactlyAsync(header.AsMemory(1, 4), ct);

        return true;
    }

    HttpRequestMessage Build(string method, string contentType, byte[] body) {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"http://127.0.0.1:{port}/exa.language_server_pb.LanguageServerService/{method}"
        ) { Content = content };
        request.Headers.Add(CsrfHeader, csrf);

        return request;
    }
}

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

        return reply.TryGetProperty("defaultOverrideModelConfig", out var config)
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

        if ((reply.TryGetProperty("trajectory", out var t) ? StringAt(t, "trajectoryId") : null) is null)
            throw new LanguageServerRpcException("GetCascadeTrajectory", 200, reply.GetRawText());

        return reply;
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
