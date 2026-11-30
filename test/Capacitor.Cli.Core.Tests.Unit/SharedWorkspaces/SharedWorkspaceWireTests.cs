using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Core.Tests.Unit.ContextLog;

namespace Capacitor.Cli.Core.Tests.Unit.SharedWorkspaces;

/// <summary>Pins the daemon mirror of the shared workspace wire to the literals the server's fixture serializes.</summary>
public class SharedWorkspaceWireTests {
    const string Launch          = """{"workspace_id":"g","path":"/w"}""";
    const string AdoptCommand    = """{"workspace_id":"g","host_agent_id":"host-1","command_id":"c1"}""";
    const string ReleaseCommand  = """{"workspace_id":"g","command_id":"c2"}""";
    const string HeldResponse    = """{"outcome":"held","path":"/w","reason":null}""";
    const string RefusedResponse = """{"outcome":"refused","path":null,"reason":"host_not_owned"}""";

    static readonly JsonSerializerContext Ctx = CapacitorJsonContext.Default;

    static T Read<T>(string literal) => (T)JsonSerializer.Deserialize(literal, typeof(T), Ctx)!;

    static string Write<T>(T value) => JsonSerializer.Serialize(value, typeof(T), Ctx);

    [Test]
    public async Task The_launch_reads_and_round_trips() {
        var value = Read<SharedWorkspaceLaunch>(Launch);
        await Assert.That(value.WorkspaceId).IsEqualTo("g");
        await Assert.That(value.Path).IsEqualTo("/w");
        await Assert.That(Write(value)).IsEqualTo(Launch);
    }

    [Test]
    public async Task The_adopt_command_reads_and_round_trips() {
        var value = Read<AdoptSharedWorkspaceCommand>(AdoptCommand);
        await Assert.That(value.WorkspaceId).IsEqualTo("g");
        await Assert.That(value.HostAgentId).IsEqualTo("host-1");
        await Assert.That(value.CommandId).IsEqualTo("c1");
        await Assert.That(Write(value)).IsEqualTo(AdoptCommand);
    }

    [Test]
    public async Task The_release_command_reads_and_round_trips() {
        var value = Read<ReleaseSharedWorkspaceCommand>(ReleaseCommand);
        await Assert.That(value.WorkspaceId).IsEqualTo("g");
        await Assert.That(value.CommandId).IsEqualTo("c2");
        await Assert.That(Write(value)).IsEqualTo(ReleaseCommand);
    }

    [Test]
    public async Task The_responses_read_and_round_trip() {
        var held = Read<SharedWorkspaceResponse>(HeldResponse);
        await Assert.That(held.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(held.Path).IsEqualTo("/w");
        await Assert.That(held.Reason).IsNull();
        await Assert.That(Write(held)).IsEqualTo(HeldResponse);

        var refused = Read<SharedWorkspaceResponse>(RefusedResponse);
        await Assert.That(refused.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Refused);
        await Assert.That(refused.Path).IsNull();
        await Assert.That(refused.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.HostNotOwned);
        await Assert.That(Write(refused)).IsEqualTo(RefusedResponse);
    }

    [Test]
    public async Task A_minimal_launch_reads_with_no_shared_workspace() {
        var value = Read<LaunchAgentCommand>(ContextWireLiterals.PinnedMinimalLaunchJson);
        await Assert.That(value.SharedWorkspace).IsNull();
        await Assert.That(Write(value)).DoesNotContain("shared_workspace");
    }

    [Test]
    public async Task A_launch_carrying_a_shared_workspace_reads_it() {
        var value = Read<LaunchAgentCommand>(
            """{"agent_id":"a","prompt":"p","model":"m","repo_path":"/r","vendor":"claude","shared_workspace":{"workspace_id":"g","path":"/w"}}""");
        await Assert.That(value.SharedWorkspace!.Value.WorkspaceId).IsEqualTo("g");
        await Assert.That(value.SharedWorkspace!.Value.Path).IsEqualTo("/w");
        await Assert.That(Write(value)).EndsWith(""","shared_workspace":{"workspace_id":"g","path":"/w"}}""");
    }

    [Test]
    public async Task Tokens_are_the_pinned_strings() {
        await Assert.That(DaemonCapabilities.SharedWorkspace).IsEqualTo("shared-workspace/1");
        await Assert.That(SharedWorkspaceLaunchFailureCodes.Unknown).IsEqualTo("shared_workspace_unknown");
        await Assert.That(SharedWorkspaceLaunchFailureCodes.Mismatch).IsEqualTo("shared_workspace_mismatch");
        await Assert.That(SharedWorkspaceLaunchFailureCodes.Borrowed).IsEqualTo("shared_workspace_borrowed");
        await Assert.That(SharedWorkspaceOutcomes.KeptUnsaved).IsEqualTo("kept_unsaved");
    }
}
