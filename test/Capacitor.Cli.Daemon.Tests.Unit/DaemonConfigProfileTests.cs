using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Daemon.Tests.Unit;

/// <summary>
/// Verifies that <see cref="DaemonConfig"/> is correctly populated from
/// <see cref="DaemonSettings"/> profile values — mirrors the logic in
/// DaemonRunner.RunAsync so that changes to either stay in sync.
/// </summary>
public class DaemonConfigProfileTests {
    // Helper: simulate the DaemonRunner profile-wiring block in isolation.
    static DaemonConfig ApplyProfileSettings(
            DaemonConfig config, DaemonSettings? profileDaemon, bool maxAgentsFromArgs = false, ManagedProfileKeys? managed = null) {
        if (string.IsNullOrEmpty(config.Name) && !string.IsNullOrEmpty(profileDaemon?.Name))
            config.Name = profileDaemon.Name;

        DaemonRunner.ApplyProfileCapacity(config, profileDaemon, maxAgentsFromArgs, profileDaemon, managed ?? ManagedProfileKeys.None);

        if (!string.IsNullOrEmpty(profileDaemon?.ClaudePath))
            config.ClaudePath = profileDaemon.ClaudePath;

        if (!string.IsNullOrEmpty(profileDaemon?.CodexPath))
            config.CodexPath = profileDaemon.CodexPath;

        return config;
    }

    // ── max_agents from profile ──────────────────────────────────────────────

    [Test]
    public async Task MaxAgents_FromProfile_Applies() {
        var config = ApplyProfileSettings(new DaemonConfig(), new DaemonSettings { MaxAgents = 3 });

        await Assert.That(config.MaxConcurrentAgents).IsEqualTo(3);
    }

    [Test]
    public async Task MaxAgents_unset_in_profile_KeepsDefault() {
        var config = ApplyProfileSettings(new DaemonConfig(), new DaemonSettings { Name = "dev" });

        await Assert.That(config.MaxConcurrentAgents).IsEqualTo(20);
    }

    [Test]
    public async Task MaxAgents_FromArgs_WinsOverProfile() {
        var config = ApplyProfileSettings(new DaemonConfig { MaxConcurrentAgents = 7 }, new DaemonSettings { MaxAgents = 3 }, maxAgentsFromArgs: true);

        await Assert.That(config.MaxConcurrentAgents).IsEqualTo(7);
    }

    [Test]
    public async Task MaxAgents_managed_wins_over_args() {
        var config = ApplyProfileSettings(new DaemonConfig { MaxConcurrentAgents = 7 }, new DaemonSettings { MaxAgents = 3 },
            maxAgentsFromArgs: true, managed: ManagedProfileKeys.Of(["daemon.max_agents"]));

        await Assert.That(config.MaxConcurrentAgents).IsEqualTo(3);
    }

    /// <summary>Under --server-url or KCAP_URL the resolution carries no profile, so the managed value must
    /// come from the effective one.</summary>
    [Test]
    public async Task MaxAgents_managed_applies_when_the_resolution_has_no_profile() {
        var config = new DaemonConfig { MaxConcurrentAgents = 7 };
        DaemonRunner.ApplyProfileCapacity(config, profileDaemon: null, maxAgentsFromArgs: true,
            managedDaemon: new DaemonSettings { MaxAgents = 3 }, ManagedProfileKeys.Of(["daemon.max_agents"]));

        await Assert.That(config.MaxConcurrentAgents).IsEqualTo(3);
    }

    [Test]
    public async Task An_invalid_max_agents_flag_stops_the_boot() {
        await Assert.That(DaemonRunner.InvalidMaxAgentsRefusal("many", ManagedProfileKeys.None))
            .IsEqualTo("Invalid --max-agents value: many (must be 0 for unlimited, or a positive integer)");
    }

    /// <summary>The flag is ignored under management whatever it holds, so a bad one is no reason to stay down.</summary>
    [Test]
    [Arguments("many")]
    [Arguments(null)]
    public async Task An_invalid_max_agents_flag_is_passed_over_when_max_agents_is_managed(string? invalid) {
        await Assert.That(DaemonRunner.InvalidMaxAgentsRefusal(invalid, ManagedProfileKeys.Of(["daemon.max_agents"]))).IsNull();
    }

    [Test]
    public async Task MaxAgents_NullProfile_KeepsDefault() {
        var config = ApplyProfileSettings(new DaemonConfig(), profileDaemon: null);

        await Assert.That(config.MaxConcurrentAgents).IsEqualTo(20);
    }

    // ── claude_path from profile ─────────────────────────────────────────────

    [Test]
    public async Task ClaudePath_FromProfile_OverridesDefault() {
        var daemon  = new DaemonSettings { ClaudePath = "/opt/claude/bin/claude" };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.ClaudePath).IsEqualTo("/opt/claude/bin/claude");
    }

    [Test]
    public async Task ClaudePath_NullInProfile_KeepsDefault() {
        var daemon  = new DaemonSettings { ClaudePath = null };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.ClaudePath).IsEqualTo("claude");
    }

    [Test]
    public async Task ClaudePath_EmptyInProfile_KeepsDefault() {
        var daemon  = new DaemonSettings { ClaudePath = "" };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.ClaudePath).IsEqualTo("claude");
    }

    [Test]
    public async Task ClaudePath_NullProfile_KeepsDefault() {
        var config = ApplyProfileSettings(new DaemonConfig(), profileDaemon: null);

        await Assert.That(config.ClaudePath).IsEqualTo("claude");
    }

    // ── codex_path from profile ──────────────────────────────────────────────

    [Test]
    public async Task CodexPath_FromProfile_OverridesDefault() {
        var daemon  = new DaemonSettings { CodexPath = "/opt/codex/bin/codex" };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.CodexPath).IsEqualTo("/opt/codex/bin/codex");
    }

    [Test]
    public async Task CodexPath_NullInProfile_KeepsDefault() {
        var daemon  = new DaemonSettings { CodexPath = null };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.CodexPath).IsEqualTo("codex");
    }

    [Test]
    public async Task CodexPath_EmptyInProfile_KeepsDefault() {
        var daemon  = new DaemonSettings { CodexPath = "" };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.CodexPath).IsEqualTo("codex");
    }

    [Test]
    public async Task CodexPath_NullProfile_KeepsDefault() {
        var config = ApplyProfileSettings(new DaemonConfig(), profileDaemon: null);

        await Assert.That(config.CodexPath).IsEqualTo("codex");
    }

    // ── both paths set simultaneously ────────────────────────────────────────

    [Test]
    public async Task BothPaths_FromProfile_OverrideBothDefaults() {
        var daemon  = new DaemonSettings { ClaudePath = "/a/claude", CodexPath = "/b/codex" };
        var config  = ApplyProfileSettings(new DaemonConfig(), daemon);

        await Assert.That(config.ClaudePath).IsEqualTo("/a/claude");
        await Assert.That(config.CodexPath).IsEqualTo("/b/codex");
    }
}
