using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core.ContextLog;

namespace Capacitor.Cli.Core.Tests.Unit.ContextLog;

/// <summary>Pins the daemon mirror of the context wire to the literals the server's fixture serializes.</summary>
public class ContextDaemonWireTests {
    static readonly JsonSerializerContext Ctx = CapacitorJsonContext.Default;

    static T Read<T>(string literal) => (T)JsonSerializer.Deserialize(literal, typeof(T), Ctx)!;

    static string Write<T>(T value) => JsonSerializer.Serialize(value, typeof(T), Ctx);

    [Test]
    public async Task The_seed_reference_reads_and_round_trips() {
        var value = Read<ContextSeedReference>(ContextWireLiterals.ContextSeedReference);
        await Assert.That(value.GrantId).IsEqualTo("g1");
        await Assert.That(value.Tier).IsEqualTo("native_inject");
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.ContextSeedReference);
    }

    [Test]
    public async Task The_seed_read_request_reads_and_round_trips() {
        var value = Read<ContextSeedReadRequest>(ContextWireLiterals.ContextSeedReadRequest);
        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(value.GrantId).IsEqualTo("g1");
        await Assert.That(value.Cursor).IsEqualTo("17");
        await Assert.That(value.MaxItems).IsEqualTo(200);
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.ContextSeedReadRequest);
    }

    [Test]
    public async Task The_seed_page_reads_and_round_trips() {
        var value = Read<ContextSeedPage>(ContextWireLiterals.ContextSeedPage);
        await Assert.That(value.Items.Count).IsEqualTo(1);
        await Assert.That(value.Items[0].GetRawText()).IsEqualTo("""{"k":1}""");
        await Assert.That(value.NextCursor).IsEqualTo("18");
        await Assert.That(value.Through).IsEqualTo("99");
        await Assert.That(value.Outcome).IsEqualTo(ContextLogReadOutcomes.Ok);
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.ContextSeedPage);
    }

    [Test]
    public async Task The_filter_reads_and_round_trips() {
        var value = Read<ContextLogFilter>(ContextWireLiterals.ContextLogFilter);
        await Assert.That(value.Authors).IsEquivalentTo(new[] { "p1" });
        await Assert.That(value.Kinds).IsEquivalentTo(new[] { "agent_message" });
        await Assert.That(value.Text).IsEqualTo("needle");
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.ContextLogFilter);
    }

    [Test]
    public async Task The_log_read_request_reads_and_round_trips() {
        var value = Read<ContextLogReadRequest>(ContextWireLiterals.ContextLogReadRequest);
        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(value.From).IsEqualTo("10");
        await Assert.That(value.To).IsEqualTo("20");
        await Assert.That(value.Filter!.Value.Authors).IsEquivalentTo(new[] { "p1" });
        await Assert.That(value.Filter!.Value.Kinds).IsEquivalentTo(new[] { "agent_message" });
        await Assert.That(value.Filter!.Value.Text).IsEqualTo("needle");
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.ContextLogReadRequest);
    }

    [Test]
    public async Task The_log_read_response_reads_and_round_trips() {
        var value = Read<ContextLogReadResponse>(ContextWireLiterals.ContextLogReadResponse);
        await Assert.That(value.Outcome).IsEqualTo(ContextLogReadOutcomes.Ok);
        await Assert.That(value.Text).IsEqualTo("hello");
        await Assert.That(value.NextFrom).IsEqualTo("21");
        await Assert.That(value.Through).IsEqualTo("99");
        await Assert.That(value.Truncated).IsTrue();
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.ContextLogReadResponse);
    }

    [Test]
    public async Task The_seed_command_reads_and_round_trips() {
        var value = Read<SeedAgentHistoryCommand>(ContextWireLiterals.SeedAgentHistoryCommand);
        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(value.Seed.GrantId).IsEqualTo("g1");
        await Assert.That(value.Seed.Tier).IsEqualTo("native_inject");
        await Assert.That(value.CommandId).IsEqualTo("c1");
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.SeedAgentHistoryCommand);
    }

    [Test]
    public async Task The_seed_response_reads_and_round_trips() {
        var value = Read<SeedAgentHistoryResponse>(ContextWireLiterals.SeedAgentHistoryResponse);
        await Assert.That(value.Outcome).IsEqualTo(SeedAgentHistoryOutcomes.Injected);
        await Assert.That(value.InjectedCount).IsEqualTo(3);
        await Assert.That(value.Reason).IsNull();
        await Assert.That(Write(value)).IsEqualTo(ContextWireLiterals.SeedAgentHistoryResponse);
    }

    [Test]
    public async Task The_connect_reads_the_vendor_capabilities() {
        var value = Read<DaemonConnect>(ContextWireLiterals.DaemonConnectArgsWithVendorCapabilities);
        await Assert.That(value.Name).IsEqualTo("d");
        await Assert.That(value.HostedVendorCapabilities!.Keys).IsEquivalentTo(new[] { "codex" });
        await Assert.That(value.HostedVendorCapabilities!["codex"]).IsEquivalentTo(new[] { HostedVendorCapabilities.SeedInject, HostedVendorCapabilities.TurnAttest });
        await Assert.That(Write(value)).EndsWith(""","hosted_vendor_capabilities":{"codex":["seed-inject/1","turn-attest/1"]}}""");
    }

    [Test]
    public async Task A_minimal_launch_reads_with_no_context_fields() {
        var value = Read<LaunchAgentCommand>(ContextWireLiterals.PinnedMinimalLaunchJson);
        await Assert.That(value.AgentId).IsEqualTo("a1");
        await Assert.That(value.ContextSeed).IsNull();
        await Assert.That(value.ContextTools).IsNull();
        await Assert.That(Write(value)).DoesNotContain("context_seed").And.DoesNotContain("context_tools");
    }

    [Test]
    public async Task A_launch_carrying_context_fields_reads_them() {
        var value = Read<LaunchAgentCommand>(
            """{"agent_id":"a","prompt":"p","model":"m","repo_path":"/r","vendor":"claude","context_seed":{"grant_id":"g1","tier":"native_inject"},"context_tools":["read_log"]}""");
        await Assert.That(value.ContextSeed!.Value.GrantId).IsEqualTo("g1");
        await Assert.That(value.ContextSeed!.Value.Tier).IsEqualTo("native_inject");
        await Assert.That(value.ContextTools).IsEquivalentTo(new[] { "read_log" });
    }

    [Test]
    public async Task A_capabilities_update_carries_vendor_capabilities_last() {
        var update = new DaemonCapabilitiesUpdate(1, null, null, null, null, null, null, null, null, null, null,
            new() { ["claude"] = [HostedVendorCapabilities.SeedFile] });
        var json = Write(update);
        await Assert.That(json).EndsWith(""","hosted_vendor_capabilities":{"claude":["seed-file/1"]}}""");
        await Assert.That(Read<DaemonCapabilitiesUpdate>(json).HostedVendorCapabilities!["claude"]).IsEquivalentTo(new[] { "seed-file/1" });
    }

    [Test]
    public async Task Tokens_are_spelled_as_the_server_spells_them() {
        await Assert.That(DaemonCapabilities.ContextSeed).IsEqualTo("context-seed/1");
        await Assert.That(DaemonCapabilities.ContextServer).IsEqualTo("context-mcp/1");
        await Assert.That(HostedVendorCapabilities.SeedInject).IsEqualTo("seed-inject/1");
        await Assert.That(HostedVendorCapabilities.SeedFile).IsEqualTo("seed-file/1");
        await Assert.That(HostedVendorCapabilities.ReservedServer).IsEqualTo("reserved-mcp/1");
        await Assert.That(HostedVendorCapabilities.TurnAttest).IsEqualTo("turn-attest/1");
        await Assert.That(ContextLogReadOutcomes.NoGrant).IsEqualTo("no_grant");
        await Assert.That(ContextLogReadOutcomes.NotVisible).IsEqualTo("not_visible");
        await Assert.That(ContextLogReadOutcomes.BadCursor).IsEqualTo("bad_cursor");
        await Assert.That(SeedAgentHistoryOutcomes.Unsupported).IsEqualTo("unsupported");
        await Assert.That(SeedAgentHistoryOutcomes.AgentBusy).IsEqualTo("agent_busy");
        await Assert.That(SeedAgentHistoryOutcomes.Failed).IsEqualTo("failed");
    }
}
