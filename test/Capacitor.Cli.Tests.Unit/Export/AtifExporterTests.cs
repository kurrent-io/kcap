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
    public async Task Recorded_int64_counts_survive_redaction_as_numbers() {
        // proto3 JSON writes an int64 as a string, so a recorded count has a digit-only value under
        // a name the secret-key vocabulary reads as a credential.
        var result = Export("""
            [{"event_type":"AssistantTextGenerated","payload":{"content":"Answer"},
              "usage":{"input_tokens":"10","output_tokens":"20","total_tokens":"30","cached_input_tokens":"4","reasoning_tokens":"5","model":"m"}}]
            """);
        TrajectoryExport.Redact(result, []);
        var metrics = result["steps"]![0]!["metrics"]!;
        await Assert.That(result.ToJsonString().Contains("[REDACTED]", StringComparison.Ordinal)).IsFalse();
        await Assert.That(metrics["prompt_tokens"]!.GetValue<long>()).IsEqualTo(10);
        await Assert.That(metrics["completion_tokens"]!.GetValue<long>()).IsEqualTo(20);
        await Assert.That(metrics["cached_tokens"]!.GetValue<long>()).IsEqualTo(4);
        await Assert.That(metrics["extra"]!["kcap_usage"]!["input_tokens"]!.GetValue<long>()).IsEqualTo(10);
        await Assert.That(metrics["extra"]!["kcap_usage"]!["reasoning_tokens"]!.GetValue<long>()).IsEqualTo(5);
        await Assert.That(metrics["extra"]!["kcap_usage"]!["model"]!.GetValue<string>()).IsEqualTo("m");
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
    public async Task Repeated_call_ids_pair_with_the_open_call_and_get_their_own_exported_id() {
        // Providers that number calls within each message send functions.bash:0 again on every turn that
        // calls bash once, each followed by the result its own turn produced.
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"functions.bash:0","tool_name":"Bash","arguments":{"command":"pwd"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"functions.bash:0","result":"/repo"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"functions.bash:0","tool_name":"Bash","arguments":{"command":"ls"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"functions.bash:0","result":"a.cs"}}
            ]
            """);
        AtifIntegrity.Validate(result);
        var steps = (JsonArray)result["steps"]!;
        await Assert.That(steps.Count).IsEqualTo(2);
        await Assert.That(steps[0]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("functions.bash:0");
        await Assert.That(steps[1]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("functions.bash:0#2");
        await Assert.That(steps[1]!["tool_calls"]![0]!["arguments"]!["command"]!.GetValue<string>()).IsEqualTo("ls");
        await Assert.That(steps[1]!["tool_calls"]![0]!["extra"]!["kcap"]!["call_id"]!.GetValue<string>()).IsEqualTo("functions.bash:0");
        await Assert.That(steps[1]!["observation"]!["results"]![0]!["source_call_id"]!.GetValue<string>()).IsEqualTo("functions.bash:0#2");
        await Assert.That(steps[1]!["observation"]!["results"]![0]!["content"]!.GetValue<string>()).IsEqualTo("a.cs");
        await Assert.That(steps[0]!["observation"]!["results"]![0]!["content"]!.GetValue<string>()).IsEqualTo("/repo");
    }

    [Test]
    public async Task Repeated_id_still_fails_while_its_earlier_call_is_unanswered() {
        await Assert.That(() => Export("""
            [{"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"same","tool_name":"Read"}]}},
             {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"same","tool_name":"Read"}]}}]
            """)).Throws<JsonException>();
    }

    [Test]
    public async Task Suffixed_export_id_never_collides_with_a_recorded_id() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read"}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"one"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Read"}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"two"}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a#2","tool_name":"Read"}]}}
            ]
            """);
        AtifIntegrity.Validate(result);
        var steps = (JsonArray)result["steps"]!;
        await Assert.That(steps[0]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(steps[1]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("a#2");
        await Assert.That(steps[2]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("a#2#2");
        await Assert.That(steps[1]!["observation"]!["results"]![0]!["content"]!.GetValue<string>()).IsEqualTo("two");
    }

    [Test]
    public async Task One_id_reused_many_times_keeps_counting_its_suffix() {
        // The suffix count resumes per id instead of restarting at #2, so a long session allocates one
        // candidate per call rather than one per suffix already handed out.
        const int calls = 200;
        var events = new JsonArray();
        for (var i = 0; i < calls; i++) {
            events.Add((JsonNode)new JsonObject {
                ["event_type"] = "AssistantToolCallsGenerated",
                ["payload"] = new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["call_id"] = "x", ["tool_name"] = "Read" }) }
            });
            events.Add((JsonNode)new JsonObject {
                ["event_type"] = "ToolResultReceived",
                ["payload"] = new JsonObject { ["call_id"] = "x", ["result"] = i }
            });
        }
        var result = AtifExporter.Convert("session", new JsonObject { ["vendor"] = "pi" }, events);
        AtifIntegrity.Validate(result);
        var steps = (JsonArray)result["steps"]!;
        await Assert.That(steps.Count).IsEqualTo(calls);
        await Assert.That(steps[0]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo("x");
        await Assert.That(steps[calls - 1]!["tool_calls"]![0]!["tool_call_id"]!.GetValue<string>()).IsEqualTo($"x#{calls}");
        await Assert.That(steps[calls - 1]!["observation"]!["results"]![0]!["source_call_id"]!.GetValue<string>()).IsEqualTo($"x#{calls}");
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
    public async Task Recorded_title_and_harness_version_are_exported_under_their_own_names() {
        var result = Export("""
            [{"event_type":"SessionStarted","payload":{"extensions":{"claude_code":{"version":"2.0.1"}}}},
             {"event_type":"UserMessageReceived","payload":{"content":"Task"}}]
            """, new JsonObject { ["vendor"] = "claude", ["title"] = "Revive the harness" });
        await Assert.That(result["extra"]!["kcap"]!["title"]!.GetValue<string>()).IsEqualTo("Revive the harness");
        await Assert.That(result["agent"]!["name"]!.GetValue<string>()).IsEqualTo("Claude Code");
        await Assert.That(result["agent"]!["version"]!.GetValue<string>()).IsEqualTo("2.0.1");
    }

    [Test]
    public async Task Title_is_absent_when_the_session_has_none() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Task"}}]""");
        await Assert.That(result["extra"]!["kcap"]!["title"]).IsNull();
    }

    [Test]
    public async Task Vendor_this_build_does_not_know_is_named_as_recorded() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Task"}}]""",
            new JsonObject { ["vendor"] = "widget" });
        await Assert.That(result["agent"]!["name"]!.GetValue<string>()).IsEqualTo("widget");
    }

    [Test]
    public async Task Session_id_is_the_dashed_guid_the_caller_passes_in() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Task"}}]""",
            sessionId: "5eed0001000040008000000000000001", agentId: "child");
        await Assert.That(result["session_id"]!.GetValue<string>()).IsEqualTo("5eed0001-0000-4000-8000-000000000001");
        await Assert.That(result["trajectory_id"]!.GetValue<string>()).IsEqualTo("5eed0001-0000-4000-8000-000000000001:child");
        await Assert.That(result["extra"]!["kcap"]!["session_id"]!.GetValue<string>()).IsEqualTo("5eed0001-0000-4000-8000-000000000001");
    }

    [Test]
    public async Task Opaque_vendor_session_id_is_kept_as_recorded() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Task"}}]""", sessionId: "sess-1");
        await Assert.That(result["session_id"]!.GetValue<string>()).IsEqualTo("sess-1");
    }



    [Test]
    public async Task Listed_credential_label_does_not_hide_the_credential_behind_it() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Task"}}]""",
            new JsonObject { ["vendor"] = "claude", ["title"] = "password: hunter2plain" });
        TrajectoryExport.Redact(result, ["password"]);
        var title = result["extra"]!["kcap"]!["title"]!.GetValue<string>();
        await Assert.That(title).DoesNotContain("hunter2plain");
        await Assert.That(title).DoesNotContain("password");
    }












    [Test]
    public async Task Listed_text_is_replaced_verbatim_where_it_was_recorded() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Order 5EED0001-0000-4000-8000-000000000001"}}]""",
            sessionId: "5eed0001-0000-4000-8000-000000000001");
        TrajectoryExport.Redact(result, ["5EED0001-0000-4000-8000-000000000001"]);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("Order [REDACTED-VALUE]");
    }

    [Test]
    public async Task Unlisted_credential_in_a_title_is_still_masked_automatically() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Task"}}]""",
            new JsonObject { ["vendor"] = "claude", ["title"] = "Rotate the ghp_012345678901234567890123456789012345 key" });
        TrajectoryExport.Redact(result, []);
        await Assert.That(result["extra"]!["kcap"]!["title"]!.GetValue<string>()).IsEqualTo("Rotate the [REDACTED] key");
    }

    [Test]
    public async Task Tool_call_and_result_are_recorded_once_beside_their_atif_fields() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Bash","tool_kind":"execute","arguments":{"command":"pytest"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"FAILED","extensions":{"claude_code":{"is_error":true}}}}
            ]
            """);
        var call = result["steps"]![0]!["tool_calls"]![0]!;
        var observation = result["steps"]![0]!["observation"]!["results"]![0]!;
        await Assert.That(call["arguments"]!["command"]!.GetValue<string>()).IsEqualTo("pytest");
        await Assert.That(call["extra"]!["kcap"]!["arguments"]).IsNull();
        await Assert.That(call["extra"]!["kcap"]!["tool_name"]).IsNull();
        await Assert.That(call["extra"]!["kcap"]!["tool_kind"]!.GetValue<string>()).IsEqualTo("execute");
        await Assert.That(observation["content"]!.GetValue<string>()).IsEqualTo("FAILED");
        await Assert.That(observation["extra"]!["kcap"]!["result"]).IsNull();
        await Assert.That(observation["extra"]!["kcap"]!["extensions"]).IsNotNull();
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
        await Assert.That(result["steps"]![0]!["tool_calls"]![0]!["arguments"]!["source"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE]");
    }

    [Test]
    public async Task Redaction_preserves_format_discriminators() {
        var result = Export("""[{"event_type":"AssistantTextGenerated","payload":{"content":"agent user ATIF-v1.7"}}]""");
        TrajectoryExport.Redact(result, ["agent", "ATIF-v1.7"]);
        await Assert.That(result["schema_version"]!.GetValue<string>()).IsEqualTo("ATIF-v1.7");
        await Assert.That(result["steps"]![0]!["source"]!.GetValue<string>()).IsEqualTo("agent");
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE] user [REDACTED-VALUE]");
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

    [Test]
    public async Task Recorded_error_flag_is_status_and_observation_without_changing_the_result() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Bash","tool_kind":"execute","arguments":{"command":"pytest","cwd":"C:\\src"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"FAILED","extensions":{"claude_code":{"is_error":true}}}}
            ]
            """);
        var call = result["steps"]![0]!["tool_calls"]![0]!;
        var observation = result["steps"]![0]!["observation"]!["results"]![0]!;
        await Assert.That(call["function_name"]!.GetValue<string>()).IsEqualTo("Bash");
        await Assert.That(call["arguments"]!["command"]!.GetValue<string>()).IsEqualTo("pytest");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["kind"]!.GetValue<string>()).IsEqualTo("execute");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["command"]!.GetValue<string>()).IsEqualTo("pytest");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["cwd"]!["shape"]!.GetValue<string>()).IsEqualTo("windows");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["cwd"]!["drive"]!.GetValue<string>()).IsEqualTo("C");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["cwd"]!["segments"]![0]!.GetValue<string>()).IsEqualTo("src");
        await Assert.That(observation["content"]!.GetValue<string>()).IsEqualTo("FAILED");
        await Assert.That(observation["extra"]!["is_error"]!.GetValue<bool>()).IsTrue();
        await Assert.That(observation["extra"]!["kcap"]!["status"]!["is_error"]!.GetValue<bool>()).IsTrue();
        await Assert.That(observation["extra"]!["kcap"]!["status"]!["exit_code"]).IsNull();
    }

    [Test]
    public async Task Error_flag_on_the_event_is_read_when_the_payload_has_none() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Bash","arguments":{"command":"pytest"}}]}},
              {"event_type":"ToolResultReceived","extensions":{"claude_code":{"is_error":false}},"payload":{"call_id":"a","result":"ok"}}
            ]
            """);
        var extra = result["steps"]![0]!["observation"]!["results"]![0]!["extra"]!;
        await Assert.That(extra["is_error"]!.GetValue<bool>()).IsFalse();
        await Assert.That(extra["kcap"]!["status"]!["is_error"]!.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task Recorded_error_flag_on_another_extension_is_the_same_status() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"shell","tool_kind":"execute","arguments":{"command":"pytest"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"failed","extensions":{"claude_code":{"is_error":null},"acp":{"is_error":true}}}}
            ]
            """);
        var extra = result["steps"]![0]!["observation"]!["results"]![0]!["extra"]!;
        await Assert.That(extra["is_error"]!.GetValue<bool>()).IsTrue();
        await Assert.That(extra["kcap"]!["status"]!["is_error"]!.GetValue<bool>()).IsTrue();
        await Assert.That(extra["kcap"]!["status"]!["exit_code"]).IsNull();
        await Assert.That(result["steps"]![0]!["observation"]!["results"]![0]!["content"]!.GetValue<string>()).IsEqualTo("failed");
    }

    [Test]
    public async Task Null_error_flag_stays_missing() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Bash","arguments":{"command":"pytest"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"ok","extensions":{"claude_code":{"is_error":null}}}}
            ]
            """);
        var extra = result["steps"]![0]!["observation"]!["results"]![0]!["extra"]!;
        await Assert.That(extra["is_error"]).IsNull();
        await Assert.That(extra["kcap"]!["status"]).IsNull();
    }

    [Test]
    public async Task Missing_status_stays_missing_even_when_the_result_text_names_an_exit_code() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Bash","arguments":{"command":"pytest"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"Exit code: 1"}}
            ]
            """);
        var extra = result["steps"]![0]!["observation"]!["results"]![0]!["extra"]!;
        await Assert.That(extra["is_error"]).IsNull();
        await Assert.That(extra["kcap"]!["status"]).IsNull();
    }

    [Test]
    public async Task Recorded_exit_code_is_status_and_the_result_text_is_unchanged() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"exec_command","tool_kind":"execute","arguments":{"cmd":"pytest -q"}}]}},
              {"event_type":"ToolResultReceived","payload":{"call_id":"a","result":"failed","extensions":{"codex":{"exec":{"exit_code":1}}}}}
            ]
            """);
        var call = result["steps"]![0]!["tool_calls"]![0]!;
        var observation = result["steps"]![0]!["observation"]!["results"]![0]!;
        await Assert.That(call["arguments"]!["cmd"]!.GetValue<string>()).IsEqualTo("pytest -q");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["command"]!.GetValue<string>()).IsEqualTo("pytest -q");
        await Assert.That(observation["content"]!.GetValue<string>()).IsEqualTo("failed");
        await Assert.That(observation["extra"]!["kcap"]!["status"]!["exit_code"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(observation["extra"]!["is_error"]).IsNull();
    }

    [Test]
    public async Task Paths_keep_their_recorded_text_and_record_windows_and_posix_shapes() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Edit","arguments":{"file_path":"C:\\Users\\a\\b.cs","path":"src/a.cs","edits":[{"path":"src\\leaf.cs"}]}}]}}
            ]
            """);
        var call = result["steps"]![0]!["tool_calls"]![0]!;
        var paths = call["extra"]!["kcap"]!["action"]!["paths"]!;
        await Assert.That(call["arguments"]!["file_path"]!.GetValue<string>()).IsEqualTo("""C:\Users\a\b.cs""");
        await Assert.That(call["arguments"]!["path"]!.GetValue<string>()).IsEqualTo("src/a.cs");
        await Assert.That(paths[0]!["text"]!.GetValue<string>()).IsEqualTo("""C:\Users\a\b.cs""");
        await Assert.That(paths[0]!["shape"]!.GetValue<string>()).IsEqualTo("windows");
        await Assert.That(paths[0]!["drive"]!.GetValue<string>()).IsEqualTo("C");
        await Assert.That(paths[0]!["segments"]![0]!.GetValue<string>()).IsEqualTo("Users");
        await Assert.That(paths[0]!["segments"]![2]!.GetValue<string>()).IsEqualTo("b.cs");
        await Assert.That(paths[1]!["shape"]!.GetValue<string>()).IsEqualTo("posix");
        await Assert.That(paths[1]!["text"]!.GetValue<string>()).IsEqualTo("src/a.cs");
        await Assert.That(paths[2]!["shape"]!.GetValue<string>()).IsEqualTo("windows");
        await Assert.That(paths[2]!["drive"]).IsNull();
        await Assert.That(paths[2]!["segments"]![1]!.GetValue<string>()).IsEqualTo("leaf.cs");
        await Assert.That(call["extra"]!["kcap"]!["action"]!["kind"]).IsNull();
    }

    [Test]
    public async Task Stored_other_kind_is_kept_and_an_unclassified_call_omits_kind() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Widget","tool_kind":"other","arguments":{}}]}},
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"b","tool_name":"Widget","arguments":{}}]}}
            ]
            """);
        await Assert.That(result["steps"]![0]!["tool_calls"]![0]!["extra"]!["kcap"]!["action"]!["kind"]!.GetValue<string>()).IsEqualTo("other");
        await Assert.That(result["steps"]![1]!["tool_calls"]![0]!["extra"]!["kcap"]!["action"]).IsNull();
    }

    [Test]
    public async Task Action_text_is_redacted_with_the_rest_of_the_trajectory() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Bash","tool_kind":"execute","arguments":{"command":"echo Alice Example","path":"C:\\Alice Example\\note.txt"}}]}}
            ]
            """);
        TrajectoryExport.Redact(result, ["Alice Example"]);
        var action = result["steps"]![0]!["tool_calls"]![0]!["extra"]!["kcap"]!["action"]!;
        await Assert.That(action["command"]!.GetValue<string>()).IsEqualTo("echo [REDACTED-VALUE]");
        await Assert.That(action["paths"]![0]!["text"]!.GetValue<string>()).IsEqualTo("""C:\[REDACTED-VALUE]\note.txt""");
        await Assert.That(result.ToJsonString().Contains("Alice Example", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Redacted_literal_in_a_recorded_property_name_is_renamed_and_structural_names_stay() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Tag","arguments":{"labels":{"Alice Example":"customer"}}}]}}
            ]
            """);
        TrajectoryExport.Redact(result, ["Alice Example", "arguments"]);
        var call = result["steps"]![0]!["tool_calls"]![0]!;
        await Assert.That(call["arguments"]!["labels"]!["[REDACTED-VALUE]"]!.GetValue<string>()).IsEqualTo("customer");
        await Assert.That(result.ToJsonString().Contains("Alice Example", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Redaction_that_makes_two_property_names_identical_refuses_the_export() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Tag","arguments":{"Alice":1,"[REDACTED-VALUE]":2}}]}}
            ]
            """);
        await Assert.That(() => TrajectoryExport.Redact(result, ["Alice"])).Throws<JsonException>();
    }

    [Test]
    public async Task Values_nested_under_a_secret_key_are_redacted_as_secrets() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Login","arguments":{"password":["supersecret"],"api_key":{"inner":"plainvalue"}}}]}}
            ]
            """);
        TrajectoryExport.Redact(result, []);
        var json = result.ToJsonString();
        await Assert.That(json.Contains("supersecret", StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains("plainvalue", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Secret_key_renamed_by_a_redact_literal_still_has_its_value_redacted() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Login","arguments":{"password":"hunter2plain"}},{"call_id":"b","tool_name":"Login","arguments":{"password":["arrayplain"]}}]}}
            ]
            """);
        TrajectoryExport.Redact(result, ["password"]);
        var json = result.ToJsonString();
        await Assert.That(json.Contains("hunter2plain", StringComparison.Ordinal)).IsFalse();
        await Assert.That(json.Contains("arrayplain", StringComparison.Ordinal)).IsFalse();
        await Assert.That(result["steps"]![0]!["tool_calls"]![0]!["arguments"]!["[REDACTED-VALUE]"]).IsNotNull();
    }

    [Test]
    public async Task Supplied_values_are_counted_and_marked_apart_from_automatic_redaction() {
        var result = Export("""
            [{"event_type":"UserMessageReceived","payload":{"content":"Alice Example met Alice Example"}},
             {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Login","arguments":{"password":"hunter2plain"}}]}}]
            """);
        var replaced = TrajectoryExport.Redact(result, ["Alice Example"]);
        await Assert.That(replaced).IsEqualTo(2);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE] met [REDACTED-VALUE]");
        await Assert.That(result["steps"]![1]!["tool_calls"]![0]!["arguments"]!["password"]!.GetValue<string>()).IsEqualTo("[REDACTED]");
    }

    [Test]
    public async Task Supplied_value_matching_never_rescans_the_marker_it_emits() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"Alice Example"}}]""");
        var replaced = TrajectoryExport.Redact(result, ["Alice Example", "VALUE"]);
        await Assert.That(replaced).IsEqualTo(1);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE]");
    }

    [Test]
    public async Task Overlapping_and_adjacent_supplied_values_are_masked_as_one_run() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"abcabc abcd"}}]""");
        var replaced = TrajectoryExport.Redact(result, ["abc", "bc", "abcd"]);
        await Assert.That(replaced).IsEqualTo(2);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>())
            .IsEqualTo("[REDACTED-VALUE] [REDACTED-VALUE]");
    }

    [Test]
    public async Task A_listed_value_starting_inside_another_is_masked_with_it() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"abcd"}}]""");
        var replaced = TrajectoryExport.Redact(result, ["ab", "bcd"]);
        await Assert.That(replaced).IsEqualTo(1);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE]");
    }

    [Test]
    public async Task Supplied_values_never_rewrite_an_automatic_marker() {
        var result = Export("""[{"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Login","arguments":{"password":"hunter2plain"}}]}}]""");
        var replaced = TrajectoryExport.Redact(result, ["REDACTED"]);
        await Assert.That(replaced).IsEqualTo(0);
        await Assert.That(result["steps"]![0]!["tool_calls"]![0]!["arguments"]!["password"]!.GetValue<string>())
            .IsEqualTo("[REDACTED]");
    }

    [Test]
    public async Task A_marker_spelling_in_the_recording_is_ordinary_text_to_the_supplied_values() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"[REDACTED] Alice Example"}}]""");
        var replaced = TrajectoryExport.Redact(result, ["[REDACTED] Alice Example"]);
        await Assert.That(replaced).IsEqualTo(1);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("[REDACTED-VALUE]");
    }

    [Test]
    public async Task Supplied_values_cannot_hide_a_label_automatic_redaction_needs() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"password: hunter2plain"}}]""");
        var replaced = TrajectoryExport.Redact(result, ["password"]);
        var message = result["steps"]![0]!["message"]!.GetValue<string>();
        await Assert.That(message.Contains("hunter2plain", StringComparison.Ordinal)).IsFalse();
        await Assert.That(message).IsEqualTo("[REDACTED-VALUE]: [REDACTED]");
        await Assert.That(replaced).IsEqualTo(1);
    }

    [Test]
    public async Task A_listed_value_spelled_inside_an_automatic_marker_relabels_it_without_unmasking() {
        var result = Export("""[{"event_type":"UserMessageReceived","payload":{"content":"password: hunter2plain"}}]""");
        var replaced = TrajectoryExport.Redact(result, ["REDACTED"]);
        await Assert.That(result["steps"]![0]!["message"]!.GetValue<string>()).IsEqualTo("password: [[REDACTED-VALUE]]");
        await Assert.That(replaced).IsEqualTo(1);
    }

    [Test]
    [Arguments(@"C:\\Users\\me\\.pi\\agent\\sessions\\--C--work--\\2026-12-08T20-08-25-503Z_01a25745-8c9e-7206-ae4a-440927aaf096.jsonl")]
    [Arguments("/home/me/.pi/agent/sessions/--work--/2026-12-08T20-08-25-503Z_01a25745-8c9e-7206-ae4a-440927aaf096.jsonl")]
    public async Task A_pi_child_session_names_its_parent_by_session_id(string parentFile) {
        var result = Export($$$"""
            [
              {"event_type":"SessionStarted","payload":{"extensions":{"pi":{"cwd":"/w","version":3,"parent_session":"{{{parentFile}}}"} } } },
              {"event_type":"UserMessageReceived","payload":{"content":"Check the tests"}}
            ]
            """);
        TrajectoryExport.Redact(result, ["parent_session_id"]);

        var kcap = result["extra"]!["kcap"]!;
        await Assert.That(kcap["parent_session_id"]!.GetValue<string>()).IsEqualTo("01a257458c9e7206ae4a440927aaf096");
        await Assert.That(kcap["omitted_event_types"]!["SessionStarted"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(result.ToJsonString().Contains(".pi", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task A_recorded_property_named_like_the_parent_link_is_still_redacted() {
        var result = Export("""
            [
              {"event_type":"AssistantToolCallsGenerated","payload":{"tool_calls":[{"call_id":"a","tool_name":"Spawn","arguments":{"parent_session_id":"p1"}}]}}
            ]
            """);
        TrajectoryExport.Redact(result, ["parent_session_id"]);

        var arguments = result["steps"]![0]!["tool_calls"]![0]!["arguments"]!;
        await Assert.That(arguments["parent_session_id"]).IsNull();
        await Assert.That(arguments["[REDACTED-VALUE]"]!.GetValue<string>()).IsEqualTo("p1");
    }

    [Test]
    [Arguments("""{"pi":{"cwd":"/w","version":3,"parent_session":null}}""")]
    [Arguments("""{"pi":{"parent_session":"/home/me/notes.jsonl"}}""")]
    [Arguments("""{"claude_code":{"parent_session":"/x/2026_01a25745-8c9e-7206-ae4a-440927aaf096.jsonl"}}""")]
    public async Task A_session_naming_no_pi_parent_file_has_no_parent_id(string extensions) {
        var result = Export($$$"""
            [
              {"event_type":"SessionStarted","payload":{"extensions":{{{extensions}}}}},
              {"event_type":"UserMessageReceived","payload":{"content":"Check the tests"}}
            ]
            """);

        await Assert.That(result["extra"]!["kcap"]!["parent_session_id"]).IsNull();
    }

    /// <summary>A Pi extension's message is a user-channel step, as Pi hands it to the model, and keeps the extension's
    /// <c>custom_type</c> beside it.</summary>
    [Test]
    public async Task A_pi_extension_message_is_a_user_step_that_keeps_its_custom_type() {
        var result = Export("""
            [
              {"event_type":"UserMessageReceived","payload":{"content":"list the files"}},
              {"event_type":"UserMessageReceived","payload":{"content":"[Answered by Mini]\nRequest: list the files",
                "extensions":{"pi":{"custom_type":"router-mini","display":true,"details":{"steps":2}}}}}
            ]
            """);

        var step = result["steps"]![1]!;
        await Assert.That(step["source"]!.GetValue<string>()).IsEqualTo("user");
        await Assert.That(step["message"]!.GetValue<string>()).IsEqualTo("[Answered by Mini]\nRequest: list the files");
        await Assert.That(step["extra"]!["kcap"]!["extensions"]!["pi"]!["custom_type"]!.GetValue<string>()).IsEqualTo("router-mini");
    }

    static JsonObject Export(string events, JsonObject? metadata = null, string sessionId = "session", string? agentId = null) =>
        AtifExporter.Convert(sessionId, metadata ?? new JsonObject { ["vendor"] = "claude" }, (JsonArray)JsonNode.Parse(events)!, agentId);
}
