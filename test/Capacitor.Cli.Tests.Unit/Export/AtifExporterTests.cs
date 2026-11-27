using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Export;

namespace Capacitor.Cli.Tests.Unit.Export;

public class AtifExporterTests {
    [Test]
    public async Task Tool_results_join_their_calls_without_reordering_steps() {
        var result = Export("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"Fix it"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{"path":"a.cs"}},{"call_id":"b","tool_name":"Read","arguments":{}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"b","result":"second"}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"first"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """);
        var steps = (JsonArray)result["steps"]!;
        await Assert.That(steps.Count).IsEqualTo(3);
        await Assert.That(steps[1]!["observation"]!["results"]![0]!["source_call_id"]!.GetValue<string>()).IsEqualTo("b");
        await Assert.That(steps[2]!["step_id"]!.GetValue<int>()).IsEqualTo(3);
        await Assert.That(result["schema_version"]!.GetValue<string>()).IsEqualTo("ATIF-v1.7");
    }

    [Test]
    public async Task Usage_includes_cached_input_and_ignores_echoes() {
        var result = Export("""
            [
              {"event_type":"AssistantThinkingGenerated","payload":{"content":"Think"},"usage":{"input_tokens":10,"output_tokens":20,"cached_input_tokens":30,"total_tokens":65},"cache_creation_tokens":5},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Answer"},"usage":{"input_tokens":10,"output_tokens":20,"total_tokens":65},"usage_is_echo":true}
            ]
            """);
        await Assert.That(result["steps"]![0]!["metrics"]!["prompt_tokens"]!.GetValue<long>()).IsEqualTo(45);
        await Assert.That(result["steps"]![1]!["metrics"]).IsNull();
    }

    [Test]
    public async Task Encrypted_reasoning_is_not_training_text_but_keeps_usage() {
        var result = Export("""
            [{"event_type":"AssistantThinkingGenerated","payload":{"content":"ciphertext","encrypted":true},"usage":{"total_tokens":30,"output_tokens":10}}]
            """);
        await Assert.That(result.ToJsonString().Contains("ciphertext", StringComparison.Ordinal)).IsFalse();
        await Assert.That(result["steps"]![0]!["reasoning_content"]).IsNull();
        await Assert.That(result["steps"]![0]!["metrics"]!["prompt_tokens"]!.GetValue<long>()).IsEqualTo(20);
    }

    [Test]
    public async Task Missing_tool_call_fails_instead_of_losing_output() {
        await Assert.That(() => Export("""[{"event_type":"ToolResultReceived","payload":{"call_id":"missing","result":"important"}}]"""))
            .Throws<JsonException>();
    }

    [Test]
    public async Task Duplicate_call_ids_fail_instead_of_misattributing_results() {
        await Assert.That(() => Export("""
            [{"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"same","tool_name":"Read"},{"call_id":"same","tool_name":"Read"}]}}]
            """)).Throws<JsonException>();
    }

    [Test]
    public async Task Unknown_repository_snapshot_stays_unknown() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Do it"}}]""");
        await Assert.That(result["extra"]!["kcap"]!["repo"]!["start_sha"]).IsNull();
        await Assert.That(result["agent"]!["version"]!.GetValue<string>()).IsEqualTo("unknown");
    }

    [Test]
    public async Task Codex_recorded_start_is_exported_without_fabricating_dirty_state() {
        var result = Export("""
            [{"event_type":"SessionStarted","payload":{"extensions":{"codex":{"cli_version":"0.1","git":{"commit_hash":"abc","repository_url":"https://github.com/o/r","branch":"original"}}}}},
             {"event_type":"UserMessageReceived","payload":{"content":"Task"}}]
            """);
        await Assert.That(result["agent"]!["version"]!.GetValue<string>()).IsEqualTo("0.1");
        await Assert.That(result["extra"]!["kcap"]!["repo"]!["start_sha"]!.GetValue<string>()).IsEqualTo("abc");
        await Assert.That(result["extra"]!["kcap"]!["repo"]!["dirty"]).IsNull();
    }

    [Test]
    public async Task Broad_redaction_that_collapses_call_ids_is_rejected() {
        var result = Export("""
            [{"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"one","tool_name":"Read"},{"call_id":"two","tool_name":"Read"}]}}]
            """);
        TrajectoryExport.Redact(result, ["one", "two"]);
        await Assert.That(() => AtifIntegrity.Validate(result)).Throws<JsonException>();
    }

    [Test]
    public async Task Argument_named_source_is_redacted_even_though_step_source_is_preserved() {
        var result = Export("""
            [{"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"x","tool_name":"Read","arguments":{"source":"agent"}}]}}]
            """);
        TrajectoryExport.Redact(result, ["agent"]);
        await Assert.That(result["steps"]![0]!["source"]!.GetValue<string>()).IsEqualTo("agent");
        await Assert.That(result["steps"]![0]!["tool_calls"]![0]!["arguments"]!["source"]!.GetValue<string>()).IsEqualTo("[REDACTED]");
    }

    [Test]
    public async Task Redaction_preserves_format_discriminators() {
        var result = Export("""[{"event_type":"AssistantTextGenerated","payload":{"content":"agent user ATIF-v1.7"}}]""");
        TrajectoryExport.Redact(result, ["agent", "ATIF-v1.7"]);
        await Assert.That(result["schema_version"]!.GetValue<string>()).IsEqualTo("ATIF-v1.7");
        await Assert.That(result["steps"]![0]!["source"]!.GetValue<string>()).IsEqualTo("agent");
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("[REDACTED] user [REDACTED]");
    }

    [Test]
    public async Task Redaction_preserves_json_and_replaces_customer_values_everywhere() {
        var result = Export("""
            [{"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Write","arguments":{"password":"supersecret","text":"Customer Alice Example"}}]}}]
            """);
        TrajectoryExport.Redact(result, ["Alice Example"]);
        var json = result.ToJsonString();
        await Assert.That(json.Contains("supersecret", StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains("Alice Example", StringComparison.Ordinal)).IsFalse();
        await Assert.That(JsonNode.Parse(json)).IsNotNull();
    }

    static JsonObject Export(string events) => AtifExporter.Convert("session", new JsonObject { ["vendor"] = "claude" }, (JsonArray)JsonNode.Parse(events)!);
}
