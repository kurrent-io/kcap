using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit;

/// <summary>
/// Boot-local carrier lifecycle for <c>KCAP_CONSENT_SEED_DEFAULT</c>,
/// <c>KCAP_EXPECT_SERVER_URL</c> and <c>KCAP_BOOT_ATTEMPT</c> — captured off ambient env into
/// <see cref="DaemonConfig"/> and immediately removed so no descendant process (PTY-spawned agent,
/// ACP child, self-respawned successor) can observe them by inheritance. Re-injection into a
/// self-respawned successor is deliberately partial: <see cref="DaemonRunner.BootCarriers.Attempt"/>
/// is per-launch-action and a self-respawn is not the app's action, so only Seed/Expect cross over.
/// </summary>
public class BootCarrierTests {
    [Test]
    public async Task Capture_reads_all_three_and_removes_them_from_ambient() {
        var env = new Dictionary<string, string?> {
            [DaemonRunner.BootCarriers.Seed] = "prompt",
            [DaemonRunner.BootCarriers.Expect] = "https://s.example",
            [DaemonRunner.BootCarriers.Attempt] = "att-1",
            ["OTHER"] = "kept",
        };
        var config = new DaemonConfig();
        DaemonRunner.CaptureBootCarriers(config, env.GetValueOrDefault, k => env.Remove(k));

        await Assert.That(config.ConsentSeedDirective).IsEqualTo("prompt");
        await Assert.That(config.ExpectedServerUrl).IsEqualTo("https://s.example");
        await Assert.That(config.BootAttemptId).IsEqualTo("att-1");
        await Assert.That(env.ContainsKey(DaemonRunner.BootCarriers.Seed)).IsFalse();
        await Assert.That(env.ContainsKey(DaemonRunner.BootCarriers.Expect)).IsFalse();
        await Assert.That(env.ContainsKey(DaemonRunner.BootCarriers.Attempt)).IsFalse();
        await Assert.That(env["OTHER"]).IsEqualTo("kept");
    }

    /// <summary>Exact-value contract: a set-but-EMPTY seed directive must read back as <c>""</c>,
    /// not null — collapsing it to null would make an empty directive indistinguishable from one
    /// never set at all, defeating BootSeed's own <c>""</c> → RefusedInvalidDirective classification.
    /// Uses the injectable dictionary seam (not real process env) so this is not sensitive to a
    /// platform's own set-but-empty-vs-unset quirks.</summary>
    [Test]
    public async Task Capture_preserves_a_set_but_empty_seed_directive_as_empty_not_null() {
        var env = new Dictionary<string, string?> {
            [DaemonRunner.BootCarriers.Seed] = "",
        };
        var config = new DaemonConfig();
        DaemonRunner.CaptureBootCarriers(config, env.GetValueOrDefault, k => env.Remove(k));

        await Assert.That(config.ConsentSeedDirective).IsEqualTo("");
        await Assert.That(config.ConsentSeedDirective).IsNotNull();
    }

    /// <summary>agy's ADC flag leaves the ambient env at boot as well: under it agy fires no hooks, so every
    /// agent and shell the daemon starts would otherwise run its own agy uncaptured. An empty value is the
    /// operator refusing ADC and must survive as empty.</summary>
    [Test]
    [Arguments("1")]
    [Arguments("")]
    public async Task Capture_moves_the_antigravity_adc_flag_out_of_ambient(string value) {
        var env    = new Dictionary<string, string?> { [AntigravityAdcFlag.Variable] = value, ["OTHER"] = "kept" };
        var config = new DaemonConfig();
        DaemonRunner.CaptureBootCarriers(config, env.GetValueOrDefault, k => env.Remove(k));

        await Assert.That(config.AntigravityAdcAuth).IsEqualTo(value);
        await Assert.That(env.ContainsKey(AntigravityAdcFlag.Variable)).IsFalse();
        await Assert.That(env["OTHER"]).IsEqualTo("kept");
    }

    /// <summary>The successor inherits the predecessor's scrubbed env, so the flag has to be handed over or an
    /// update silently moves hosted agy off ADC.</summary>
    [Test]
    [Arguments("1")]
    [Arguments("")]
    public async Task Respawn_successor_env_reinjects_the_antigravity_adc_flag(string value) {
        using var root = new TempConfigRoot();

        var captured = DetachedRespawnStrategy.SuccessorEnvOverlay(new DaemonConfig { AntigravityAdcAuth = value, ConfigRoot = root.Root });
        var absent   = DetachedRespawnStrategy.SuccessorEnvOverlay(new DaemonConfig { ConfigRoot = root.Root });

        await Assert.That(captured[AntigravityAdcFlag.Variable]).IsEqualTo(value);
        await Assert.That(absent.ContainsKey(AntigravityAdcFlag.Variable)).IsFalse();
    }

    [Test]
    public async Task Respawn_successor_env_reinjects_seed_and_expectation_but_not_attempt() {
        using var root = new TempConfigRoot();

        var config = new DaemonConfig {
            ConsentSeedDirective = "prompt", ExpectedServerUrl = "https://s.example", BootAttemptId = "att-1",
            // Per test, so the stamp below is the overlay's own doing and not the ambient root leaking in.
            ConfigRoot = root.Root,
        };
        var env = DetachedRespawnStrategy.SuccessorEnvOverlay(config);

        await Assert.That(env[DaemonRunner.BootCarriers.Seed]).IsEqualTo("prompt");
        await Assert.That(env[DaemonRunner.BootCarriers.Expect]).IsEqualTo("https://s.example");
        // an attempt id is per-ACTION; a self-respawn is not the app's action:
        await Assert.That(env.ContainsKey(DaemonRunner.BootCarriers.Attempt)).IsFalse();
        // The successor is the same daemon: it must not re-derive a root, or an update could move
        // which config it runs on.
        await Assert.That(env[ConfigRoot.ConfigDirEnvVar]).IsEqualTo(root.Directory);
    }
}
