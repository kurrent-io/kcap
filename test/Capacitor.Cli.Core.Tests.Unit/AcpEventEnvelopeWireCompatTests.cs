using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>
/// Wire-compat guard: <see cref="AcpEventEnvelope"/>/<see cref="AcpBatchAck"/> are daemon-local
/// mirrors of the server's <c>Capacitor.Server.Core.Acp.AcpEventEnvelope</c> / <c>AcpBatchAck</c>
/// (<c>src/Capacitor.Server.Core/Acp/AcpEventEnvelope.cs</c> in the server repository) — they cross the SignalR wire to the
/// server's <c>CapacitorHub.AcpSessionStarted</c>/<c>AcpSessionEvents</c> hub methods, so a
/// field-name/casing mismatch would silently break the wire. The server has NO explicit
/// <c>[JsonPropertyName]</c> attributes on either type — every property rides the wire under its
/// SignalR JSON protocol's <c>JsonNamingPolicy.SnakeCaseLower</c> (see server
/// <c>Program.cs</c>'s <c>AddSignalR().AddJsonProtocol(...)</c>), exactly the same naming policy this
/// context's <see cref="CapacitorJsonContext"/> is configured with (see the
/// <c>AcpInteractionRequest_round_trips_and_uses_snake_case_server_contract_wire_shape</c> precedent
/// in <c>AcpInteractionMessagesTests</c>). This test locks in every expected snake_case property name
/// so a rename here (or there) fails loudly instead of silently breaking ACP transcript forwarding.
/// </summary>
public class AcpEventEnvelopeWireCompatTests {
    [Test]
    public async Task AcpEventEnvelope_serializes_every_field_under_its_expected_snake_case_wire_name() {
        var env = new AcpEventEnvelope(
            ContractVersion:   1,
            Seq:               7,
            Kind:              AcpEventKind.ToolCall,
            Text:              "hello",
            ThinkingEncrypted: true,
            ToolCallId:        "call-1",
            ToolName:          "bash",
            ToolInputJson:     """{"command":"ls"}""",
            ToolKind:          AcpToolKind.Execute,
            ToolResult:        "ok",
            ToolIsError:       true,
            Model:             "claude-opus-4-8",
            Cwd:               "/repo",
            RawSessionId:      "raw-sess-1",
            SessionMode:       "agent",
            EndReason:         "completed",
            ContextUsedTokens:   142_000,
            ContextWindowTokens: 200_000,
            TimestampIso:      "2026-07-08T00:00:00Z",
            Ephemeral:         true,
            ItemId:            "item-42",
            RepoOwner:         "kurrent-io",
            RepoName:          "widgets",
            RepoRemoteUrl:     "https://github.com/kurrent-io/widgets.git",
            RepoBranch:        "main",
            RecordingMachineId:  "mach-1",
            RecordingDaemonName: "laptop",
            RecordingAccountId:  "work",
            RecordingConfigDir:  "/home/a/.kiro",
            AgentId:           "agent-7",
            AgentType:         "general-purpose",
            Credits:            0.25,
            ContextUsedPercent: 1.5
        );

        var json = JsonSerializer.Serialize(env, CapacitorJsonContext.Default.AcpEventEnvelope);

        // Every server-side property name, snake_cased — field-for-field per AcpEventEnvelope.cs.
        JsonObject expected = new() {
            ["contract_version"]      = 1,
            ["seq"]                   = 7,
            ["kind"]                  = AcpEventKind.ToolCall,
            ["text"]                  = "hello",
            ["thinking_encrypted"]    = true,
            ["tool_call_id"]          = "call-1",
            ["tool_name"]             = "bash",
            ["tool_input_json"]       = """{"command":"ls"}""",
            ["tool_kind"]             = "execute",
            ["tool_result"]           = "ok",
            ["tool_is_error"]         = true,
            ["repo_owner"]            = "kurrent-io",
            ["repo_name"]             = "widgets",
            ["repo_remote_url"]       = "https://github.com/kurrent-io/widgets.git",
            ["repo_branch"]           = "main",
            ["recording_machine_id"]  = "mach-1",
            ["recording_daemon_name"] = "laptop",
            ["recording_account_id"]  = "work",
            ["recording_config_dir"]  = "/home/a/.kiro",
            ["agent_id"]              = "agent-7",
            ["agent_type"]            = "general-purpose",
            ["model"]                 = "claude-opus-4-8",
            ["cwd"]                   = "/repo",
            ["raw_session_id"]        = "raw-sess-1",
            ["session_mode"]          = "agent",
            ["end_reason"]            = "completed",
            ["context_used_tokens"]   = 142_000,
            ["context_window_tokens"] = 200_000,
            ["timestamp_iso"]         = "2026-07-08T00:00:00Z",
            ["ephemeral"]             = true,
            ["item_id"]               = "item-42",
            ["credits"]               = 0.25,
            ["context_used_percent"]  = 1.5
        };
        await Assert.That(WireJson.Pick(json, expected)).IsEqualTo(expected.ToJsonString());

        var back = JsonSerializer.Deserialize(json, CapacitorJsonContext.Default.AcpEventEnvelope);
        await Assert.That(back.Seq).IsEqualTo(7L);
        await Assert.That(back.Kind).IsEqualTo(AcpEventKind.ToolCall);
        await Assert.That(back.ToolInputJson).IsEqualTo("""{"command":"ls"}""");
        await Assert.That(back.ToolIsError).IsTrue();
        await Assert.That(back.ContextUsedTokens).IsEqualTo(142_000L);
        await Assert.That(back.ContextWindowTokens).IsEqualTo(200_000L);
        await Assert.That(back.Ephemeral).IsTrue();
        await Assert.That(back.ItemId).IsEqualTo("item-42");
        await Assert.That(back.ToolKind).IsEqualTo(AcpToolKind.Execute);
    }

    [Test]
    public async Task AcpEventEnvelope_defaults_the_ephemeral_lane_fields_to_canonical() {
        var env = new AcpEventEnvelope(Seq: 4, Kind: AcpEventKind.AssistantText, Text: "hi");

        await Assert.That(env.Ephemeral).IsFalse();
        await Assert.That(env.ItemId).IsNull();

        var json = JsonSerializer.Serialize(env, CapacitorJsonContext.Default.AcpEventEnvelope);
        JsonObject expected = new() { ["ephemeral"] = false };
        await Assert.That(WireJson.Pick(json, expected)).IsEqualTo(expected.ToJsonString());
    }

    [Test]
    public async Task AcpEventEnvelope_defaults_ContractVersion_to_1_and_omits_nothing_unexpected() {
        // Mirrors the server's `public int ContractVersion { get; init; } = 1;` default exactly —
        // a translator that forgets to stamp ContractVersion must still produce a valid v1 envelope.
        var env = new AcpEventEnvelope(Seq: 0, Kind: AcpEventKind.SessionStarted);

        await Assert.That(env.ContractVersion).IsEqualTo(1);

        var json = JsonSerializer.Serialize(env, CapacitorJsonContext.Default.AcpEventEnvelope);
        JsonObject expected = new() { ["contract_version"] = 1 };
        await Assert.That(WireJson.Pick(json, expected)).IsEqualTo(expected.ToJsonString());
    }

    [Test]
    public async Task AcpEventKind_constants_match_the_server_contracts_wire_values() {
        // Field-for-field against Capacitor.Server.Core.Acp.AcpEventKind's string constants.
        await Assert.That(AcpEventKind.SessionStarted).IsEqualTo("session_started");
        await Assert.That(AcpEventKind.UserMessage).IsEqualTo("user_message");
        await Assert.That(AcpEventKind.AssistantText).IsEqualTo("assistant_text");
        await Assert.That(AcpEventKind.AssistantThinking).IsEqualTo("assistant_thinking");
        await Assert.That(AcpEventKind.ToolCall).IsEqualTo("tool_call");
        await Assert.That(AcpEventKind.ToolResult).IsEqualTo("tool_result");
        await Assert.That(AcpEventKind.SessionTitle).IsEqualTo("session_title");
        await Assert.That(AcpEventKind.SessionEnded).IsEqualTo("session_ended");
        await Assert.That(AcpEventKind.Usage).IsEqualTo("usage");
        await Assert.That(AcpEventKind.SystemNote).IsEqualTo("system_note");
        await Assert.That(AcpEventKind.Plan).IsEqualTo("plan");
        await Assert.That(AcpEventKind.TokenUsage).IsEqualTo("token_usage");
        await Assert.That(AcpEventKind.CreditUsage).IsEqualTo("credit_usage");
    }

    [Test]
    public async Task TokenUsage_envelope_carries_every_additive_bucket_under_its_snake_case_name() {
        // The additive-billing delta lane. Distinct from the context-occupancy Usage kind —
        // the server stamps these into $usage metadata. Field-for-field vs the server mirror.
        var env = new AcpEventEnvelope(
            Kind:                       AcpEventKind.TokenUsage,
            Model:                      "gpt-5-codex",
            UsageInputTokens:           1200,
            UsageCachedInputTokens:     300,
            UsageCacheWriteInputTokens: 64,
            UsageOutputTokens:          450,
            UsageReasoningTokens:       128);

        var json = JsonSerializer.Serialize(env, CapacitorJsonContext.Default.AcpEventEnvelope);
        JsonObject expected = new() {
            ["kind"]                           = "token_usage",
            ["usage_input_tokens"]             = 1200,
            ["usage_cached_input_tokens"]      = 300,
            ["usage_cache_write_input_tokens"] = 64,
            ["usage_output_tokens"]            = 450,
            ["usage_reasoning_tokens"]         = 128
        };
        await Assert.That(WireJson.Pick(json, expected)).IsEqualTo(expected.ToJsonString());

        var back = JsonSerializer.Deserialize(json, CapacitorJsonContext.Default.AcpEventEnvelope);
        await Assert.That(back.UsageInputTokens).IsEqualTo(1200L);
        await Assert.That(back.UsageCachedInputTokens).IsEqualTo(300L);
        await Assert.That(back.UsageCacheWriteInputTokens).IsEqualTo(64L);
        await Assert.That(back.UsageOutputTokens).IsEqualTo(450L);
        await Assert.That(back.UsageReasoningTokens).IsEqualTo(128L);
        await Assert.That(back.Model).IsEqualTo("gpt-5-codex");
    }

    [Test]
    public async Task AcpBatchAck_round_trips_a_gap_reject_shape_with_snake_case_field_names() {
        // Mirrors the server's `AcpBatchAck(long AcceptedSeq, long PersistedSeq, long? ExpectedNextSeq = null)`
        // — a gap-reject ack sets ExpectedNextSeq (the daemon's resend cursor).
        const string serverShapedJson = """{"accepted_seq":4,"persisted_seq":4,"expected_next_seq":5}""";

        var ack = JsonSerializer.Deserialize(serverShapedJson, CapacitorJsonContext.Default.AcpBatchAck);

        await Assert.That(ack.AcceptedSeq).IsEqualTo(4L);
        await Assert.That(ack.PersistedSeq).IsEqualTo(4L);
        await Assert.That(ack.ExpectedNextSeq).IsEqualTo(5L);

        var json = JsonSerializer.Serialize(ack, CapacitorJsonContext.Default.AcpBatchAck);
        JsonObject expected = new() { ["accepted_seq"] = 4, ["persisted_seq"] = 4, ["expected_next_seq"] = 5 };
        await Assert.That(WireJson.Pick(json, expected)).IsEqualTo(expected.ToJsonString());
    }

    [Test]
    public async Task AcpBatchAck_success_ack_has_null_ExpectedNextSeq() {
        var ack  = new AcpBatchAck(AcceptedSeq: 10, PersistedSeq: 10);
        var json = JsonSerializer.Serialize(ack, CapacitorJsonContext.Default.AcpBatchAck);

        await Assert.That(ack.ExpectedNextSeq).IsNull();
        JsonObject expected = new() { ["accepted_seq"] = 10, ["expected_next_seq"] = null };
        await Assert.That(WireJson.Pick(json, expected)).IsEqualTo(expected.ToJsonString());
    }

    // ── Source-claim / confirm outcomes (mirror the server's AcpSessionSourceClaim / ConfirmSessionLaunch) ──
    // These are RETURNED BY the server hub methods, so the daemon only ever DESERIALIZES them (never
    // sends them). The contract is therefore: the daemon must decode the exact shape the server emits —
    // snake_case properties + camelCase enum values (JsonNamingPolicy.CamelCase on the server's
    // JsonStringEnumConverter). JsonStringEnumConverter deserialization is case-insensitive, so the
    // server's camelCase maps onto the daemon's members; these tests lock that in against the real
    // server wire strings.

    [Test]
    public async Task AcpSourceClaimOutcome_deserializes_the_servers_wire_shape() {
        // Exactly what the server's AcpSessionSourceClaim emits for a Bound claim.
        var bound = JsonSerializer.Deserialize(
            """{"outcome":"bound","ownership_token":3,"accepted_seq":-1}""",
            CapacitorJsonContext.Default.AcpSourceClaimOutcome);
        await Assert.That(bound.Outcome).IsEqualTo(AcpBindOutcome.Bound);
        await Assert.That(bound.OwnershipToken).IsEqualTo(3L);
        await Assert.That(bound.AcceptedSeq).IsEqualTo(-1L);

        var rejected = JsonSerializer.Deserialize(
            """{"outcome":"rejected","ownership_token":0,"accepted_seq":0}""",
            CapacitorJsonContext.Default.AcpSourceClaimOutcome);
        await Assert.That(rejected.Outcome).IsEqualTo(AcpBindOutcome.Rejected);
    }

    /// A server that predates the field rejects nothing it never sees, so it rides the wire only when set.
    [Test]
    public async Task SourceEventId_never_rides_the_wire() {
        var json = JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "hi", SourceEventId: Guid.NewGuid()),
            CapacitorJsonContext.Default.AcpEventEnvelope);

        await Assert.That(json).IsEqualTo(JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "hi"),
            CapacitorJsonContext.Default.AcpEventEnvelope));
    }

    [Test]
    public async Task Prompt_images_never_ride_the_wire() {
        var json = JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "hi",
                Images: [new PromptImage(Guid.NewGuid(), "a.png", "image/png", Data: [1, 2, 3])]),
            CapacitorJsonContext.Default.AcpEventEnvelope);

        await Assert.That(json).IsEqualTo(JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "hi"),
            CapacitorJsonContext.Default.AcpEventEnvelope));
    }

    [Test]
    public async Task DispatchId_rides_the_wire_only_when_set() {
        var dispatch = Guid.NewGuid();
        var set   = JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, DispatchId: dispatch), CapacitorJsonContext.Default.AcpEventEnvelope);
        var unset = JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage), CapacitorJsonContext.Default.AcpEventEnvelope);

        JsonObject expected = new() { ["dispatch_id"] = dispatch.ToString() };
        await Assert.That(WireJson.Pick(set, expected)).IsEqualTo(expected.ToJsonString());
        await Assert.That(unset).DoesNotContain("dispatch_id");
    }

    [Test]
    public async Task TurnId_rides_the_wire_only_when_set() {
        var set   = JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, TurnId: "turn-3"), CapacitorJsonContext.Default.AcpEventEnvelope);
        var unset = JsonSerializer.Serialize(new AcpEventEnvelope(Kind: AcpEventKind.UserMessage), CapacitorJsonContext.Default.AcpEventEnvelope);

        JsonObject expected = new() { ["turn_id"] = "turn-3" };
        await Assert.That(WireJson.Pick(set, expected)).IsEqualTo(expected.ToJsonString());
        await Assert.That(unset).DoesNotContain("turn_id");
    }

    [Test]
    public async Task AcpLaunchConfirmOutcome_deserializes_every_server_camelCase_value() {
        // Including the multi-word member, which rides the wire as "alreadyConfirmed" — the one most
        // likely to silently mismatch a naming policy.
        await Assert.That(Decode(@"""confirmed""")).IsEqualTo(AcpLaunchConfirmOutcome.Confirmed);
        await Assert.That(Decode(@"""alreadyConfirmed""")).IsEqualTo(AcpLaunchConfirmOutcome.AlreadyConfirmed);
        await Assert.That(Decode(@"""superseded""")).IsEqualTo(AcpLaunchConfirmOutcome.Superseded);
        await Assert.That(Decode(@"""notFound""")).IsEqualTo(AcpLaunchConfirmOutcome.NotFound);

        static AcpLaunchConfirmOutcome Decode(string json) =>
            JsonSerializer.Deserialize(json, CapacitorJsonContext.Default.AcpLaunchConfirmOutcome);
    }
}
