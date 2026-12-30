using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Models.Transcripts;
using Capacitor.Models.Transcripts.Replay;

namespace Capacitor.Tests.Helpers;

/// Stored events written as their payload's JSON, with names where the events refer to each other.
public static class RecordedEvents {
    static readonly string[] References = ["anchor_event_id", "target_event_id", "event_id", "call_event_id"];

    static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public static readonly RecordingSource Root = new("session");

    public static RecordingSource Child(string name) => new("session", name);

    public static Guid Id(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));

    public static CanonicalEvent Event(string name, string type, string payload) {
        var node = JsonNode.Parse(payload)!.AsObject();
        Name(node);
        node["timestamp"] ??= Start.ToString("O");

        var parsed = CanonicalEventJson.TryParse(type, node.ToJsonString()) ?? throw new JsonException($"{name}: the {type} payload does not read");
        return new(type, parsed, Id(name), DateTimeOffset.Parse(node["timestamp"]!.GetValue<string>(), CultureInfo.InvariantCulture));
    }

    public static CanonicalEvent Call(string name, params string[] calls) => Event(name, CanonicalEventTypes.AssistantToolCallsGenerated, $$"""{"tool_calls":[{{string.Join(",", calls)}}]}""");

    public static CanonicalEvent Call(string name, string callId) => Call(name, [$$"""{"call_id":"{{callId}}","tool_name":"Read","tool_kind":"read","arguments":{"file_path":"a.cs"} }"""]);

    public static CanonicalEvent Result(string name, string callId, string outcome = "succeeded") =>
        Event(name, CanonicalEventTypes.ToolResultReceived, $$"""{"call_id":"{{callId}}","outcome":"{{outcome}}","origin":"reported","result":"{{name}}"}""");

    public static CanonicalEvent Progress(string name, string callId) => Event(name, CanonicalEventTypes.ToolProgressReported, $$"""{"call_id":"{{callId}}","content":"{{name}}"}""");

    public static CanonicalEvent Amend(string name, string target, string evidence) =>
        Event(name, CanonicalEventTypes.ToolResultAmended, $$"""{"target_event_id":"{{target}}",{{evidence}}}""");

    public static CanonicalEvent Text(string name) => Event(name, CanonicalEventTypes.AssistantTextGenerated, """{"content":"text"}""");

    /// Charges <paramref name="charged"/>, echoing on the others.
    public static CanonicalEvent Usage(string name, int total, string charged, params string[] echoes) {
        string[] targets = [$$"""{"event_id":"{{charged}}","is_echo":false}""", .. echoes.Select(e => $$"""{"event_id":"{{e}}","is_echo":true}""")];
        return Event(name, CanonicalEventTypes.UsageApplied, $$"""{"anchor_event_id":"{{charged}}","usage":{"total_tokens":{{total}}},"targets":[{{string.Join(",", targets)}}]}""");
    }

    public static ToolHistory Read(params CanonicalEvent[] events) => Read(SourceEnd.Open, events);

    public static ToolHistory Read(SourceEnd end, params CanonicalEvent[] events) {
        var replay = new ToolReplay();
        replay.Add(Root, events);
        replay.SetEnd(Root, end);
        return replay.Read();
    }

    /// Reads events from after the source's start, as a page of a longer history has them.
    public static ToolHistory ReadPage(params CanonicalEvent[] events) {
        var replay = new ToolReplay();
        replay.Add(Root, events);
        replay.SetStart(Root, SourceStart.Cut);
        return replay.Read();
    }

    /// One of the histories the tool-use design publishes. Skill inventories and loads belong to another reader and are
    /// passed over, as a reader passes over any event it does not know.
    public static ToolHistory DesignExample(string scenario) {
        var path    = Path.Combine(RepoTree.Root(), "docs", "superpowers", "specs", "canonical-tool-use.examples.json");
        var example = JsonNode.Parse(File.ReadAllText(path))!.AsArray().Single(s => s!["scenario"]!.GetValue<string>() == scenario)!;
        var replay  = new ToolReplay();

        foreach (var evt in example["events"]!.AsArray()) {
            var type = evt!["type"]!.GetValue<string>();
            if (type is "SkillsAvailable" or "SkillLoaded") continue;

            var source = evt["source"]!.GetValue<string>();
            replay.Add(source == "root" ? Root : Child(source), Event(evt["id"]!.GetValue<string>(), type, evt["payload"]!.ToJsonString()));
        }

        return replay.Read();
    }

    static void Name(JsonNode node) {
        switch (node) {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToList()) {
                    if (value is JsonValue text && References.Contains(key)) obj[key] = Id(text.GetValue<string>()).ToString();
                    else if (value is not null && key is not ("arguments" or "extensions")) Name(value);
                }

                break;
            case JsonArray list:
                foreach (var item in list) if (item is not null) Name(item);
                break;
        }
    }
}
