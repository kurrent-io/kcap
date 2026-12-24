using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Export;

namespace Capacitor.Cli.Tests.Unit.Export;

public class OpenAiMessagesExporterTests {
    [Test]
    public async Task Conversation_reasoning_and_tools_become_openai_messages() {
        var result = OpenAiMessagesExporter.Convert(Trajectory("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"Fix it"}},
              {"event_type":"AssistantThinkingGenerated","payload":{"content":"Inspect the file"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{"path":"a.cs"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"contents"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """));
        var messages = (JsonArray)result["messages"]!;
        await Assert.That(messages.Count).IsEqualTo(4);
        await Assert.That(messages[0]!["role"]!.GetValue<string>()).IsEqualTo("user");
        await Assert.That(messages[0]!["content"]!.GetValue<string>()).IsEqualTo("Fix it");
        await Assert.That(messages[1]!["role"]!.GetValue<string>()).IsEqualTo("assistant");
        await Assert.That(messages[1]!["content"]!.GetValue<string>()).IsEqualTo("<think>\nInspect the file\n</think>");
        await Assert.That(messages[1]!["reasoning_content"]).IsNull();
        var call = messages[1]!["tool_calls"]![0]!;
        await Assert.That(call["id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(call["type"]!.GetValue<string>()).IsEqualTo("function");
        await Assert.That(call["function"]!["name"]!.GetValue<string>()).IsEqualTo("Read");
        var arguments = JsonNode.Parse(call["function"]!["arguments"]!.GetValue<string>()!);
        await Assert.That(arguments!["path"]!.GetValue<string>()).IsEqualTo("a.cs");
        await Assert.That(messages[2]!["role"]!.GetValue<string>()).IsEqualTo("tool");
        await Assert.That(messages[2]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(messages[2]!.AsObject().Select(pair => pair.Key)).IsEquivalentTo(["role", "tool_call_id", "content"]);
        await Assert.That(messages[2]!["content"]!.GetValue<string>()).IsEqualTo("contents");
        await Assert.That(messages[3]!["content"]!.GetValue<string>()).IsEqualTo("Done");
        var tools = (JsonArray)result["tools"]!;
        await Assert.That(tools.Count).IsEqualTo(1);
        await Assert.That(tools[0]!["type"]!.GetValue<string>()).IsEqualTo("function");
        await Assert.That(tools[0]!["function"]!["name"]!.GetValue<string>()).IsEqualTo("Read");
        await Assert.That(tools[0]!["function"]!["parameters"]!["type"]!.GetValue<string>()).IsEqualTo("object");
    }

    [Test]
    public async Task Repeated_recorded_call_ids_keep_distinct_message_references() {
        var result = OpenAiMessagesExporter.Convert(Trajectory("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"x","tool_name":"Read","arguments":{}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"x","result":"one"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"x","tool_name":"Read","arguments":{}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"x","result":"two"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """));
        var messages = (JsonArray)result["messages"]!;
        await Assert.That(messages.Count).IsEqualTo(5);
        await Assert.That(messages[0]!["tool_calls"]![0]!["id"]!.GetValue<string>()).IsEqualTo("x");
        await Assert.That(messages[0]!["content"]).IsNull();
        await Assert.That(messages[1]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("x");
        await Assert.That(messages[2]!["tool_calls"]![0]!["id"]!.GetValue<string>()).IsEqualTo("x#2");
        await Assert.That(messages[3]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("x#2");
        await Assert.That(messages[4]!["content"]!.GetValue<string>()).IsEqualTo("Done");
    }

    [Test]
    public async Task Empty_and_encrypted_only_steps_are_omitted() {
        var result = OpenAiMessagesExporter.Convert(Trajectory("""
            [
              {"event_type":"AssistantThinkingGenerated","payload":{"content":"ciphertext","encrypted":true}},
              {"event_type":"ContextCompacted","payload":{"pre_tokens":100}},
              {"event_type":"UserMessageReceived","payload":{"content":"Still here"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """));
        var messages = (JsonArray)result["messages"]!;
        await Assert.That(messages.Count).IsEqualTo(2);
        await Assert.That(messages[0]!["content"]!.GetValue<string>()).IsEqualTo("Still here");
        await Assert.That(messages[1]!["content"]!.GetValue<string>()).IsEqualTo("Done");
        await Assert.That(result.ToJsonString().Contains("ciphertext", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Trajectory_without_exportable_messages_is_rejected() {
        var trajectory = Trajectory("""
            [{"event_type":"AssistantThinkingGenerated","payload":{"content":"ciphertext","encrypted":true}}]
            """);
        await Assert.That(() => OpenAiMessagesExporter.Convert(trajectory)).Throws<JsonException>();
    }

    [Test]
    public async Task Trajectory_without_an_assistant_message_is_rejected() {
        var trajectory = Trajectory("""[{"event_type":"UserMessageReceived","payload":{"content":"No answer"}}]""");
        await Assert.That(() => OpenAiMessagesExporter.Convert(trajectory))
            .Throws<JsonException>();
    }

    [Test]
    public async Task Trajectory_ending_with_user_is_rejected() {
        var trajectory = Trajectory("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"First"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Answer"}},
              {"event_type":"UserMessageReceived","payload":{"content":"Unanswered"}}
            ]
            """);
        await Assert.That(() => OpenAiMessagesExporter.Convert(trajectory)).Throws<JsonException>();
    }

    [Test]
    public async Task Trajectory_ending_with_tool_result_is_rejected() {
        var trajectory = Trajectory("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"Run"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"contents"}}
            ]
            """);
        await Assert.That(() => OpenAiMessagesExporter.Convert(trajectory)).Throws<JsonException>();
    }

    [Test]
    public async Task Trajectory_ending_with_assistant_tool_call_is_allowed() {
        var trajectory = Trajectory("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"Run"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{}}]}}
            ]
            """);
        var result = OpenAiMessagesExporter.Convert(trajectory);
        var messages = (JsonArray)result["messages"]!;
        await Assert.That(messages.Count).IsEqualTo(2);
        await Assert.That(messages[1]!["role"]!.GetValue<string>()).IsEqualTo("assistant");
        await Assert.That(messages[1]!["content"]).IsNull();
        await Assert.That(((JsonArray)result["tools"]!).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Trajectory_with_nonfinal_unanswered_tool_call_is_rejected() {
        var trajectory = Trajectory("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"Run"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{}}]}},
              {"event_type":"UserMessageReceived","payload":{"content":"Never mind"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Okay"}}
            ]
            """);
        await Assert.That(() => OpenAiMessagesExporter.Convert(trajectory)).Throws<JsonException>();
    }

    [Test]
    public async Task Interleaved_user_turn_between_tool_call_and_result_is_rejected() {
        var trajectory = Trajectory("""
            [
              {"event_number":1,"event_type":"UserMessageReceived","payload":{"content":"Run"}},
              {"event_number":2,"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{}}]}},
              {"event_number":3,"event_type":"UserMessageReceived","payload":{"content":"Wait"}},
              {"event_number":4,"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"contents"}},
              {"event_number":5,"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """, includeResultEventNumber: true);
        await Assert.That(() => OpenAiMessagesExporter.Convert(trajectory)).Throws<JsonException>();
    }

    [Test]
    public async Task Tool_results_keep_their_recorded_event_positions() {
        var result = OpenAiMessagesExporter.Convert(Trajectory("""
            [
              {"event_number":1,"event_type":"UserMessageReceived","payload":{"content":"Check both"}},
              {"event_number":2,"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read","arguments":{}}]}},
              {"event_number":3,"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"b","tool_name":"Read","arguments":{}}]}},
              {"event_number":4,"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"one"}},
              {"event_number":5,"event_type":"ToolResultReceived","payload":{"call_id":"b","result":"two"}},
              {"event_number":6,"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """, includeResultEventNumber: true));
        var messages = (JsonArray)result["messages"]!;
        await Assert.That(messages.Count).IsEqualTo(5);
        await Assert.That(messages[0]!["role"]!.GetValue<string>()).IsEqualTo("user");
        await Assert.That(messages[1]!["role"]!.GetValue<string>()).IsEqualTo("assistant");
        await Assert.That(messages[2]!["role"]!.GetValue<string>()).IsEqualTo("tool");
        await Assert.That(messages[3]!["role"]!.GetValue<string>()).IsEqualTo("tool");
        await Assert.That(messages[4]!["role"]!.GetValue<string>()).IsEqualTo("assistant");
        await Assert.That(messages[1]!["tool_calls"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(messages[1]!["tool_calls"]![0]!["id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(messages[1]!["tool_calls"]![1]!["id"]!.GetValue<string>()).IsEqualTo("b");
        await Assert.That(messages[2]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(messages[3]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("b");
        await Assert.That(messages[4]!["content"]!.GetValue<string>()).IsEqualTo("Done");
        await Assert.That(((JsonArray)result["tools"]!).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Invalid_openai_tool_names_get_distinct_schema_safe_aliases() {
        var result = OpenAiMessagesExporter.Convert(Trajectory("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[
                {"call_id":"a","tool_name":"bad/tool","arguments":{}},
                {"call_id":"b","tool_name":"bad.tool","arguments":{}}
              ]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"one"}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"b","result":"two"}},
              {"event_type":"AssistantTextGenerated","payload":{"content":"Done"}}
            ]
            """));
        var messages = (JsonArray)result["messages"]!;
        var first = messages[0]!["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>();
        var second = messages[0]!["tool_calls"]![1]!["function"]!["name"]!.GetValue<string>();
        await Assert.That(first).StartsWith("tool_");
        await Assert.That(second).StartsWith("tool_");
        await Assert.That(first).IsNotEqualTo(second);
        var tools = (JsonArray)result["tools"]!;
        await Assert.That(tools.Count).IsEqualTo(2);
        await Assert.That(tools[0]!["function"]!["name"]!.GetValue<string>()).IsEqualTo(first);
        await Assert.That(tools[1]!["function"]!["name"]!.GetValue<string>()).IsEqualTo(second);
    }

    [Test]
    public async Task Tree_becomes_root_first_depth_first_jsonl_rows() {
        var root = Trajectory("""
            [{"event_type":"UserMessageReceived","payload":{"content":"root"}},
             {"event_type":"AssistantTextGenerated","payload":{"content":"root answer"}}]
            """);
        var child = Trajectory("""[{"event_type":"AssistantTextGenerated","payload":{"content":"child"}}]""");
        var grandchild = Trajectory("""
            [{"event_type":"UserMessageReceived","payload":{"content":"grandchild"}},
             {"event_type":"AssistantTextGenerated","payload":{"content":"grandchild answer"}}]
            """);
        child["subagent_trajectories"] = new JsonArray(grandchild);
        root["subagent_trajectories"] = new JsonArray(child);

        var rows = OpenAiMessagesExporter.ConvertTree(root);

        await Assert.That(rows.Count).IsEqualTo(3);
        await Assert.That(rows[0]["messages"]![0]!["content"]!.GetValue<string>()).IsEqualTo("root");
        await Assert.That(rows[1]["messages"]![0]!["content"]!.GetValue<string>()).IsEqualTo("child");
        await Assert.That(rows[2]["messages"]![0]!["content"]!.GetValue<string>()).IsEqualTo("grandchild");
    }

    static JsonObject Trajectory(string events, bool includeResultEventNumber = false) =>
        AtifExporter.Convert("session", new JsonObject { ["vendor"] = "claude" }, (JsonArray)JsonNode.Parse(events)!, includeResultEventNumber: includeResultEventNumber);
}
