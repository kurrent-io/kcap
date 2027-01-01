using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// The session behind an MCP tool call on Kiro's KAS engine, in kiro-cli and in Kiro Crew alike. KAS tells a
/// server nothing of the session, and Crew pools one server across every chat, but KAS writes each call to the
/// session's log as pending before it reaches the server. The caller is the one session whose log holds that
/// call, a kcap server's tool with these arguments, still unanswered; two such sessions name neither.
/// </summary>
public static class KiroToolCaller {
    /// <summary>KAS writes the call, or its approval, just before making it, so an older log is another session's.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    /// <summary>A pending call sits at the end of its log; reading only this much keeps a long session cheap.</summary>
    const int TailBytes = 1 << 20;

    public static Guid? Find(string sessionsRoot, string tool, JsonNode? arguments, DateTime nowUtc) {
        Guid? caller = null;

        foreach (var (id, dir) in KiroKasSessions.Enumerate(sessionsRoot)) {
            if (KiroKasSessions.Messages(dir) is not { } log || nowUtc - File.GetLastWriteTimeUtc(log) > Window) continue;
            if (!HasPending(log, tool, arguments)) continue;
            if (caller is not null) return null;

            caller = id;
        }

        return caller;
    }

    static bool HasPending(string log, string tool, JsonNode? arguments) {
        var pending = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var line in Tail(log)) {
            if (Parse(line)?["payload"] is not JsonObject payload || Text(payload["toolCallId"]) is not { } callId) continue;

            switch (Text(payload["type"])) {
                case "tool_call":
                    pending[callId] = IsCall(payload, tool, arguments);
                    break;
                case "tool_result":
                    pending.Remove(callId);
                    break;
            }
        }

        return pending.ContainsValue(true);
    }

    /// <summary>A loaded tool is called through KAS's own <c>tool_call</c>, naming it <c>tool::&lt;server&gt;::&lt;tool&gt;</c>;
    /// a tool called by name is titled <c>@&lt;server&gt;/&lt;tool&gt;</c>.</summary>
    static bool IsCall(JsonObject payload, string tool, JsonNode? arguments) {
        var args = payload["args"] as JsonObject;

        if (Text(payload["toolName"]) == "tool_call")
            return args is not null
                && IsKcapTool(Text(args["tool_id"]), "tool::", $"::{tool}")
                && SameArguments(args["arguments"], arguments);

        return IsKcapTool(Text(payload["title"]), "@", $"/{tool}") && SameArguments(args, arguments);
    }

    /// <summary>Whether <paramref name="name"/> is this tool on a server of kcap's, whatever the config calls the server.</summary>
    static bool IsKcapTool(string? name, string prefix, string suffix) =>
        name is not null && name.Length > prefix.Length + suffix.Length
     && name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(suffix, StringComparison.Ordinal)
     && KcapMcpServers.HasToolsets(name[prefix.Length..^suffix.Length]);

    static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    static bool SameArguments(JsonNode? logged, JsonNode? sent) =>
        JsonNode.DeepEquals(Empty(logged), Empty(sent));

    static JsonNode? Empty(JsonNode? node) => node is JsonObject { Count: 0 } ? null : node;

    static JsonNode? Parse(string line) {
        try {
            return JsonNode.Parse(line);
        } catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) {
            return null;
        }
    }

    static IEnumerable<string> Tail(string log) {
        string text;

        try {
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - TailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();

            // The first line of a tail read mid-file is a fragment.
            if (start > 0 && text.IndexOf('\n') is var cut and >= 0) text = text[(cut + 1)..];
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            yield break;
        }

        foreach (var line in text.Split('\n'))
            if (line.Length > 0) yield return line;
    }
}
