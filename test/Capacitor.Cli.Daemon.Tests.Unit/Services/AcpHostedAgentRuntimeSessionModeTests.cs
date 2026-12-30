using System.Text.Json;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A launch that depends on the vendor's approval mode starts only in that mode, and nothing is
/// asked of the agent before that is known.</summary>
public class AcpHostedAgentRuntimeSessionModeTests {
    static JsonElement SessionNew(string modes) =>
        JsonElement.Parse($$"""{"sessionId":"{{FakeAcpAgent.FixedSessionId}}"{{modes}}}""");

    [Test]
    public async Task The_required_mode_starts() {
        await using var h = new AcpRuntimeHarness(requiredSessionMode: "smart-approve");
        h.Fake.SetSessionNewResult(SessionNew(""","modes":{"currentModeId":"smart-approve","availableModes":[]}"""));

        await h.StartAsync();

        await Assert.That(h.Runtime.SessionId).IsEqualTo(FakeAcpAgent.FixedSessionId);
    }

    [Test]
    [Arguments(""","modes":{"currentModeId":"auto-approve","availableModes":[]}""", "auto-approve")]
    [Arguments(""","modes":{"availableModes":[]}""", "none")]
    [Arguments("", "none")]
    public async Task Any_other_mode_fails_the_launch_before_a_prompt(string modes, string reported) {
        await using var h = new AcpRuntimeHarness(requiredSessionMode: "smart-approve");
        h.Fake.SetSessionNewResult(SessionNew(modes));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(h.StartAsync);

        await Assert.That(ex!.Message).StartsWith("acp_session_mode_mismatch");
        await Assert.That(ex.Message).Contains(reported);
        await Assert.That(h.Fake.ReceivedCalls.Select(c => c.Method)).DoesNotContain("session/prompt");
    }
}
