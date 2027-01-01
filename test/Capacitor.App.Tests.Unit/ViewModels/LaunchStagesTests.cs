using Capacitor.App.ViewModels;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// <summary>The starting line names the harness as the launcher does, not by its vendor token.</summary>
public class LaunchStagesTests {
    [Test]
    [Arguments("mistral-vibe", "Starting Mistral Vibe")]
    [Arguments("opencode", "Starting OpenCode")]
    [Arguments("newvendor", "Starting Newvendor")]
    [Arguments("", "Starting agent")]
    public async Task StartingText_names_the_harness(string vendor, string expected) =>
        await Assert.That(LaunchStages.StartingText(vendor, null)).IsEqualTo(expected);

    [Test]
    public async Task StartingText_adds_a_reported_stage() =>
        await Assert.That(LaunchStages.StartingText("codex", "thread_started")).IsEqualTo("Starting Codex · Thread started");
}
