using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Grok;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

/// <summary>
/// The <c>usage</c> on a <c>session/prompt</c> response, in the shapes Gemini, Copilot and OpenCode
/// each sent for one trivial turn.
/// </summary>
public class AcpPromptUsageTests {
    const string Gemini = """
        {"stopReason":"end_turn","usage":{"inputTokens":40762,"outputTokens":1,"thoughtTokens":63,"totalTokens":40763},
         "_meta":{"quota":{"token_count":{"input_tokens":40762,"output_tokens":1},
                  "model_usage":[{"model":"gemini-3.8-flash","token_count":{"input_tokens":40762,"output_tokens":1}}]}}}
        """;

    const string Copilot = """
        {"stopReason":"end_turn","usage":{"inputTokens":65759,"outputTokens":4,"totalTokens":65763,"thoughtTokens":0,
                                          "cachedReadTokens":0,"cachedWriteTokens":65755}}
        """;

    const string OpenCode = """
        {"stopReason":"end_turn","usage":{"inputTokens":38589,"outputTokens":8,"totalTokens":38702,"thoughtTokens":35,
                                          "cachedReadTokens":70},"_meta":{}}
        """;

    static JsonElement Result(string json) => JsonElement.Parse(json);

    [Test]
    public async Task Gemini_names_its_own_model() {
        var usage = AcpPromptUsage.Read(Result(Gemini), sessionModel: "ignored").Single();

        await Assert.That(usage.Kind).IsEqualTo(AcpEventKind.TokenUsage);
        await Assert.That(usage.Model).IsEqualTo("gemini-3.8-flash");
        await Assert.That(usage.UsageInputTokens).IsEqualTo(40762);
        await Assert.That(usage.UsageOutputTokens).IsEqualTo(1);
        await Assert.That(usage.UsageReasoningTokens).IsEqualTo(63);
    }

    [Test]
    public async Task Gemini_reports_each_model_when_a_turn_used_several() {
        const string twoModels = """
            {"usage":{"inputTokens":300,"outputTokens":30,"totalTokens":330},
             "_meta":{"quota":{"model_usage":[{"model":"gemini-3.8-flash","token_count":{"input_tokens":100,"output_tokens":10}},
                                              {"model":"gemini-3.1-pro","token_count":{"input_tokens":200,"output_tokens":20}}]}}}
            """;

        var usage = AcpPromptUsage.Read(Result(twoModels), sessionModel: null);

        await Assert.That(usage.Select(u => $"{u.Model} {u.UsageInputTokens} {u.UsageOutputTokens}").ToList())
            .IsEquivalentTo(["gemini-3.8-flash 100 10", "gemini-3.1-pro 200 20"]);
    }

    [Test]
    public async Task Gemini_quota_counts_are_read_when_the_response_has_no_usage() {
        const string quotaOnly = """
            {"stopReason":"end_turn","_meta":{"quota":{"model_usage":[{"model":"gemini-3.8-flash","token_count":{"input_tokens":120,"output_tokens":7}}]}}}
            """;

        var usage = AcpPromptUsage.Read(Result(quotaOnly), sessionModel: null).Single();

        await Assert.That($"{usage.Model} {usage.UsageInputTokens} {usage.UsageOutputTokens}").IsEqualTo("gemini-3.8-flash 120 7");
    }

    /// <summary>Copilot counts the cached tiers inside inputTokens; OpenCode adds them on top. Both arrive gross.</summary>
    [Test]
    [Arguments(Copilot,  65759L, 0L,  65755L)]
    [Arguments(OpenCode, 38659L, 70L, 0L)]
    public async Task Input_is_carried_gross_of_the_cached_tiers(string json, long input, long cacheRead, long cacheWrite) {
        var usage = AcpPromptUsage.Read(Result(json), sessionModel: "claude-sonnet-4.5").Single();

        await Assert.That(usage.Model).IsEqualTo("claude-sonnet-4.5");
        await Assert.That(usage.UsageInputTokens).IsEqualTo(input);
        await Assert.That(usage.UsageCachedInputTokens).IsEqualTo(cacheRead);
        await Assert.That(usage.UsageCacheWriteInputTokens).IsEqualTo(cacheWrite);
    }

    /// <summary>The server drops usage that names no model, so there is nothing to send.</summary>
    [Test]
    [Arguments(Copilot)]
    [Arguments("""{"stopReason":"end_turn"}""")]
    public async Task Without_a_model_or_usage_nothing_is_reported(string json) =>
        await Assert.That(AcpPromptUsage.Read(Result(json), sessionModel: null)).IsEmpty();

    [Test]
    public async Task The_runtime_reports_a_turns_usage_under_the_sessions_model() {
        await using var h = new AcpRuntimeHarness();
        h.Fake.SetSessionNewResult(FakeAcpAgent.BuildSessionNewResult(FakeAcpAgent.FixedSessionId, "claude-sonnet-4.5", [("claude-sonnet-4.5", "Sonnet")]));
        h.Fake.EnqueuePromptScript([], Result(OpenCode));

        await h.StartAsync();

        var usage = await h.ReadUntilAsync(e => e.Kind == AcpEventKind.TokenUsage);
        await Assert.That(usage.Model).IsEqualTo("claude-sonnet-4.5");
        await Assert.That(usage.UsageInputTokens).IsEqualTo(38659);
    }

    /// <summary>A vendor with its own usage reader is counted there, so a usage object on its response is not
    /// read a second time. The marker after the response proves the turn was read.</summary>
    [Test]
    public async Task A_vendor_with_its_own_reader_is_not_counted_twice() {
        await using var h = new AcpRuntimeHarness(GrokTurnUsage.Read);
        h.Fake.SetSessionNewResult(FakeAcpAgent.BuildSessionNewResult(FakeAcpAgent.FixedSessionId, "grok-4.5", [("grok-4.5", "Grok")]));
        h.Fake.EnqueuePromptScript([], Result(OpenCode));

        await h.StartAsync();
        await h.Runtime.SendUserInputAsync("second");

        var seen = new List<AcpEventEnvelope>();
        await h.ReadUntilAsync(e => { seen.Add(e); return e.Kind == AcpEventKind.AssistantText; });
        await Assert.That(seen.Any(e => e.Kind == AcpEventKind.TokenUsage)).IsFalse();
    }

    const string CopilotSecondTurn = """
        {"stopReason":"end_turn","usage":{"inputTokens":131600,"outputTokens":10,"totalTokens":131610,"thoughtTokens":0,
                                          "cachedReadTokens":65755,"cachedWriteTokens":65835}}
        """;

    /// <summary>Copilot's response carries the process's total so far, so the second turn is the increase; every
    /// other vendor's response is the turn's own usage and passes through.</summary>
    [Test]
    [Arguments(HarnessId.Copilot,  65841L, 65755L, 80L,    6L)]
    [Arguments(HarnessId.OpenCode, 131600L, 65755L, 65835L, 10L)]
    public async Task A_second_turn_is_reported_as_its_own_usage(HarnessId vendor, long input, long cacheRead, long cacheWrite, long output) {
        var descriptor = vendor == HarnessId.Copilot ? AcpVendorDescriptors.Copilot : AcpVendorDescriptors.OpenCode;
        await using var h = new AcpRuntimeHarness(promptUsageIsRunningTotal: descriptor.PromptUsageIsRunningTotal);
        h.Fake.SetSessionNewResult(FakeAcpAgent.BuildSessionNewResult(FakeAcpAgent.FixedSessionId, "claude-sonnet-4.5", [("claude-sonnet-4.5", "Sonnet")]));
        h.Fake.EnqueuePromptScript([], Result(Copilot));
        h.Fake.EnqueuePromptScript([], Result(CopilotSecondTurn));

        await h.StartAsync();
        var first = await h.ReadUntilAsync(e => e.Kind == AcpEventKind.TokenUsage);
        await h.Runtime.SendUserInputAsync("second");
        var second = await h.ReadUntilAsync(e => e.Kind == AcpEventKind.TokenUsage);

        await Assert.That(first.UsageInputTokens).IsEqualTo(65759);
        await Assert.That(second.UsageInputTokens).IsEqualTo(input);
        await Assert.That(second.UsageCachedInputTokens).IsEqualTo(cacheRead);
        await Assert.That(second.UsageCacheWriteInputTokens).IsEqualTo(cacheWrite);
        await Assert.That(second.UsageOutputTokens).IsEqualTo(output);
    }

    /// <summary>A relaunched Copilot counts from zero again, so its first total is that turn's usage in full.</summary>
    [Test]
    public async Task A_running_total_starts_over_on_a_new_connection() {
        await using var before = new AcpConnection(new MemoryStream(), new MemoryStream(), NullLogger.Instance);
        await using var after  = new AcpConnection(new MemoryStream(), new MemoryStream(), NullLogger.Instance);
        var total = new AcpRunningUsageTotal();

        total.TakeTurn(before, AcpPromptUsage.Read(Result(CopilotSecondTurn), "claude-sonnet-4.5").Single());
        var resumed = total.TakeTurn(after, AcpPromptUsage.Read(Result(Copilot), "claude-sonnet-4.5").Single());

        await Assert.That(resumed.UsageInputTokens).IsEqualTo(65759);
        await Assert.That(resumed.UsageCacheWriteInputTokens).IsEqualTo(65755);
    }
}
