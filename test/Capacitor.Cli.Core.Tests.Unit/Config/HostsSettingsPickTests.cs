using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Tests.Unit.Config;

public class HostsSettingsPickTests {
    [Test]
    [Arguments(true, "https://managed.example", "https://env.example", "https://managed.example")]
    [Arguments(false, "https://mine.example", "https://env.example", "https://env.example")]
    [Arguments(false, "https://mine.example", null, "https://mine.example")]
    [Arguments(false, null, " ", "https://default.example")]
    [Arguments(true, null, "https://env.example", "https://env.example")]
    public async Task A_managed_host_wins_then_the_environment_then_the_user(
            bool managed, string? configured, string? environment, string expected) =>
        await Assert.That(HostsSettings.Pick(managed, configured, environment, "https://default.example")).IsEqualTo(expected);
}
