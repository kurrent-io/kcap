using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.Tests.Unit.ContextLog;

namespace Capacitor.Cli.Core.Tests.Unit.GroupChats;

/// <summary>Pins the daemon mirror of the guest posture and <c>post_reply</c> wire to the server's literals.</summary>
public class GuestDaemonWireTests {
    const string PostureCommand   = """{"agent_id":"a1","posture":"read_only","command_id":"c1"}""";
    const string AppliedResponse  = """{"outcome":"applied","reason":null}""";
    const string RelaunchResponse = """{"outcome":"relaunch_required","reason":"ambient_servers_disabled"}""";
    const string ReplyRequest     = """{"agent_id":"a1","turn_id":"33333333-3333-3333-3333-333333333333","text":"the answer"}""";
    const string AcceptedResponse = """{"outcome":"accepted","detail":null}""";
    const string TooLongResponse  = """{"outcome":"too_long","detail":"65536"}""";

    static readonly Guid Turn = Guid.Parse("33333333-3333-3333-3333-333333333333");

    static readonly JsonSerializerContext Ctx = CapacitorJsonContext.Default;

    static T Read<T>(string literal) => (T)JsonSerializer.Deserialize(literal, typeof(T), Ctx)!;

    static string Write<T>(T value) => JsonSerializer.Serialize(value, typeof(T), Ctx);

    [Test]
    public async Task The_posture_command_reads_and_round_trips() {
        var value = Read<SetAgentPostureCommand>(PostureCommand);
        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(value.Posture).IsEqualTo(AgentPostures.ReadOnly);
        await Assert.That(value.CommandId).IsEqualTo("c1");
        await Assert.That(Write(value)).IsEqualTo(PostureCommand);
    }

    [Test]
    public async Task The_posture_responses_read_and_round_trip() {
        var applied = Read<AgentPostureResponse>(AppliedResponse);
        await Assert.That(applied.Outcome).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(applied.Reason).IsNull();
        await Assert.That(Write(applied)).IsEqualTo(AppliedResponse);

        var relaunch = Read<AgentPostureResponse>(RelaunchResponse);
        await Assert.That(relaunch.Outcome).IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
        await Assert.That(relaunch.Reason).IsEqualTo("ambient_servers_disabled");
        await Assert.That(Write(relaunch)).IsEqualTo(RelaunchResponse);
    }

    [Test]
    public async Task The_reply_request_reads_and_round_trips() {
        var value = Read<GroupChatReplyRequest>(ReplyRequest);
        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(value.TurnId).IsEqualTo(Turn);
        await Assert.That(value.Text).IsEqualTo("the answer");
        await Assert.That(Write(value)).IsEqualTo(ReplyRequest);
    }

    [Test]
    public async Task The_reply_responses_read_and_round_trip() {
        var accepted = Read<GroupChatReplyResponse>(AcceptedResponse);
        await Assert.That(accepted.Outcome).IsEqualTo(GroupChatReplyOutcomes.Accepted);
        await Assert.That(accepted.Detail).IsNull();
        await Assert.That(Write(accepted)).IsEqualTo(AcceptedResponse);

        var tooLong = Read<GroupChatReplyResponse>(TooLongResponse);
        await Assert.That(tooLong.Outcome).IsEqualTo(GroupChatReplyOutcomes.TooLong);
        await Assert.That(tooLong.Detail).IsEqualTo("65536");
        await Assert.That(Write(tooLong)).IsEqualTo(TooLongResponse);
    }

    [Test]
    public async Task A_minimal_launch_reads_with_no_posture() {
        var value = Read<LaunchAgentCommand>(ContextWireLiterals.PinnedMinimalLaunchJson);
        await Assert.That(value.Posture).IsNull();
        await Assert.That(Write(value)).DoesNotContain("\"posture\"");
    }

    [Test]
    public async Task A_launch_carrying_a_posture_reads_it_last() {
        var value = Read<LaunchAgentCommand>(
            """{"agent_id":"a","prompt":"p","model":"m","repo_path":"/r","vendor":"claude","shared_workspace":{"workspace_id":"g","path":"/w"},"posture":"read_only"}""");
        await Assert.That(value.Posture).IsEqualTo(AgentPostures.ReadOnly);
        await Assert.That(Write(value)).EndsWith(""","shared_workspace":{"workspace_id":"g","path":"/w"},"posture":"read_only"}""");
    }

    [Test]
    [Arguments(typeof(AgentPostures), nameof(AgentPostures.ReadOnly), "read_only")]
    [Arguments(typeof(AgentPostures), nameof(AgentPostures.Write), "write")]
    [Arguments(typeof(AgentPostureOutcomes), nameof(AgentPostureOutcomes.Applied), "applied")]
    [Arguments(typeof(AgentPostureOutcomes), nameof(AgentPostureOutcomes.RelaunchRequired), "relaunch_required")]
    [Arguments(typeof(AgentPostureOutcomes), nameof(AgentPostureOutcomes.Refused), "refused")]
    [Arguments(typeof(GroupChatReplyOutcomes), nameof(GroupChatReplyOutcomes.Accepted), "accepted")]
    [Arguments(typeof(GroupChatReplyOutcomes), nameof(GroupChatReplyOutcomes.Duplicate), "duplicate")]
    [Arguments(typeof(GroupChatReplyOutcomes), nameof(GroupChatReplyOutcomes.TurnNotOpen), "turn_not_open")]
    [Arguments(typeof(GroupChatReplyOutcomes), nameof(GroupChatReplyOutcomes.NotSentToAgent), "not_sent_to_agent")]
    [Arguments(typeof(GroupChatReplyOutcomes), nameof(GroupChatReplyOutcomes.TooLong), "too_long")]
    [Arguments(typeof(DaemonCapabilities), nameof(DaemonCapabilities.AgentPosture), "agent-posture/1")]
    [Arguments(typeof(HostedVendorCapabilities), nameof(HostedVendorCapabilities.AskReadOnly), "ask-read-only/1")]
    [Arguments(typeof(HostedVendorCapabilities), nameof(HostedVendorCapabilities.PostureLive), "posture-live/1")]
    [Arguments(typeof(ContextServerWire), nameof(ContextServerWire.PostReply), "post_reply")]
    [Arguments(typeof(ContextServerWire), nameof(ContextServerWire.PostReplyLeaf), "/context/post-reply")]
    public async Task A_token_pins_its_server_literal(Type owner, string name, string literal) {
        var field = owner.GetField(name)!;
        await Assert.That((string)field.GetRawConstantValue()!).IsEqualTo(literal);
    }
}
