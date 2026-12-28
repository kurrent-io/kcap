using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Kiro;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Kiro;

/// <summary>Credits from Kiro's v2 engine, which reports them in its own <c>_kiro.dev/metadata</c> notification,
/// shaped as kiro-cli 3.10.1 sends it.</summary>
public class KiroAcpUsageTests {
    const string Metering =
        """[{"value":0.25,"unit":"credit"},{"value":0.5,"unit":"credit"},{"value":9,"unit":"token"}]""";

    static JsonElement Frame(string? metering, string sessionId = FakeAcpAgent.FixedSessionId) =>
        JsonElement.Parse($$"""
            {"jsonrpc":"2.0","method":"_kiro.dev/metadata","params":{"sessionId":"{{sessionId}}","contextUsagePercentage":6.5
             {{(metering is null ? "" : ",\"meteringUsage\":" + metering)}} } }
            """.ReplaceLineEndings(""));

    static AcpNotification Notification(string? metering) =>
        new("_kiro.dev/metadata", Frame(metering).GetProperty("params").Clone());

    [Test]
    public async Task The_hosted_kiro_row_sends_a_v2_turns_credits_once() {
        await using var h = new AcpRuntimeHarness(AcpVendorDescriptors.Kiro.TurnUsageReader);
        var marker = FakeAcpAgent.BuildSessionUpdateNotification(FakeAcpAgent.FixedSessionId, FakeAcpAgent.BuildAgentMessageChunkUpdate("done"));
        h.Fake.EnqueuePromptScript([Frame(null), Frame(Metering), Frame(Metering, "another-session"), marker],
            JsonElement.Parse("""{"stopReason":"end_turn"}"""));

        await h.StartAsync();

        var seen = new List<AcpEventEnvelope>();
        await h.ReadUntilAsync(e => { seen.Add(e); return e.Kind == AcpEventKind.AssistantText; });
        var usage = seen.Single(e => e.Kind == AcpEventKind.CreditUsage);
        await Assert.That(usage.Credits).IsEqualTo(0.75);
        await Assert.That(usage.ContextUsedPercent).IsEqualTo(6.5);
    }

    [Test]
    [Arguments(null)]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("""[7,{"unit":"credit","value":"0.5"}]""")]
    [Arguments("""[{"unit":"credit","value":1e999}]""")]
    [Arguments("""[{"unit":"credit","value":1.7e308},{"unit":"credit","value":1.7e308}]""")]
    public async Task Metadata_without_credits_reports_nothing(string? metering) =>
        await Assert.That(KiroAcpUsage.ReadMetadata(Notification(metering))).IsEmpty();

    [Test]
    public async Task A_v3_usage_that_json_cannot_carry_is_dropped() {
        var completion = JsonElement.Parse(
            """{"_meta":{"kiro":{"kind":"turn_completion","promptTurnSummaries":[{"unit":"credit","usage":1.7e308},{"unit":"credit","usage":1.7e308}]}}}""");
        var context = JsonElement.Parse("""{"_meta":{"kiro":{"kind":"context_usage","contextUsage":{"usagePercentage":1e999}}}}""");

        await Assert.That(KiroAcpUsage.TurnCredits(completion)).IsNull();
        await Assert.That(KiroAcpUsage.ContextPercent(context)).IsNull();
    }
}
