using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli.Tests.Unit.SessionStartMemory;

public class WakeUpsNudgeEmitterTests {
    [TempHome] public required TempHome Home { get; init; }
    [TempDir]  public required TempDir  Tmp  { get; init; }

    HarnessRegistry Harnesses => TestHarnesses.Under(Home);

    static readonly SessionStartAudience Hosted = new(IsHosted: true, IsFlowParticipant: false);

    string CodexConfig(params string[] servers) =>
        Tmp.CreateFile("config.toml", string.Concat(servers.Select(s =>
            $"[mcp_servers.kcap-{s}]\ncommand = \"kcap\"\nargs = [\"mcp\", \"{s}\"]\n\n")));

    static SessionStartAudience NotWakeable(string session) => session switch {
        "terminal"         => SessionStartAudience.Interactive,
        "flow participant" => new(IsHosted: true, IsFlowParticipant: true),
        _                  => Hosted with { IsHeadless = true }
    };

    [Test]
    public async Task A_hosted_agent_with_kcap_flows_is_told_to_schedule_a_wake_up_and_end_its_turn() {
        var nudge = WakeUpsNudgeEmitter.Resolve(HarnessId.Codex, Harnesses, Hosted, CodexConfig("flows"));

        await Assert.That(nudge).IsEqualTo(WakeUpsNudgeEmitter.Text);
        await Assert.That(nudge!).StartsWith("## Wake-ups\n");
        await Assert.That(nudge).Contains("`schedule_wakeup`");
        await Assert.That(nudge).Contains("then end your turn");
    }

    [Test]
    [Arguments("terminal")]
    [Arguments("flow participant")]
    [Arguments("headless hosted run")]
    public async Task A_session_that_cannot_be_woken_gets_nothing(string session) {
        await Assert.That(WakeUpsNudgeEmitter.Resolve(HarnessId.Codex, Harnesses, NotWakeable(session), CodexConfig("flows"))).IsNull();
    }

    [Test]
    public async Task A_hosted_agent_without_kcap_flows_gets_nothing() {
        await Assert.That(WakeUpsNudgeEmitter.Resolve(HarnessId.Codex, Harnesses, Hosted, CodexConfig("plans"))).IsNull();
    }

    [Test]
    public async Task The_composed_session_start_context_carries_it_for_a_hosted_agent() {
        var nudges = SessionNudges.Resolve(HarnessId.Codex, "s1", profile: null, Harnesses, PlanEntitlements.Unknown, Hosted,
                                           cwd: null, Home, CodexConfig("workitems", "plans", "flows"));

        await Assert.That(nudges!).Contains("## Plans");
        await Assert.That(nudges).Contains(WakeUpsNudgeEmitter.Text);
    }
}
