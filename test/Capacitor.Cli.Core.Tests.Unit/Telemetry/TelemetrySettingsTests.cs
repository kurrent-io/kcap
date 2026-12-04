using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class TelemetrySettingsTests {
    static TelemetryDecision Resolve(bool? persisted = null, params (string Key, string? Value)[] env) =>
        TelemetrySettings.Resolve(env.ToDictionary(e => e.Key, e => e.Value), persisted);

    [Test]
    public async Task Enabled_by_default() {
        await Assert.That(Resolve().Enabled).IsTrue();
    }

    [Test]
    [Arguments("0")]
    [Arguments("off")]
    [Arguments("false")]
    [Arguments("no")]
    [Arguments("OFF")]
    public async Task Kcap_telemetry_disables(string value) {
        await Assert.That(Resolve(null, ("KCAP_TELEMETRY", value)).Enabled).IsFalse();
    }

    [Test]
    [Arguments("1")]
    [Arguments("on")]
    [Arguments("true")]
    [Arguments("yes")]
    public async Task Kcap_telemetry_enables(string value) {
        await Assert.That(Resolve(null, ("KCAP_TELEMETRY", value)).Enabled).IsTrue();
    }

    [Test]
    public async Task Do_not_track_disables() {
        await Assert.That(Resolve(null, ("DO_NOT_TRACK", "1")).Enabled).IsFalse();
    }

    [Test]
    public async Task Do_not_track_zero_does_not_disable() {
        await Assert.That(Resolve(null, ("DO_NOT_TRACK", "0")).Enabled).IsTrue();
    }

    // Documented precedence: the kcap-specific variable is the deliberate, more specific
    // statement and is the only way to opt back in on a machine with a blanket DO_NOT_TRACK.
    [Test]
    public async Task Kcap_telemetry_outranks_do_not_track_in_both_directions() {
        await Assert.That(Resolve(null, ("DO_NOT_TRACK", "1"), ("KCAP_TELEMETRY", "1")).Enabled).IsTrue();
        await Assert.That(Resolve(null, ("DO_NOT_TRACK", "0"), ("KCAP_TELEMETRY", "0")).Enabled).IsFalse();
    }

    [Test]
    public async Task Persisted_flag_applies_when_no_env_override() {
        await Assert.That(Resolve(persisted: false).Enabled).IsFalse();
        await Assert.That(Resolve(persisted: true).Enabled).IsTrue();
    }

    [Test]
    public async Task Env_outranks_persisted_flag() {
        await Assert.That(Resolve(persisted: false, ("KCAP_TELEMETRY", "1")).Enabled).IsTrue();
        await Assert.That(Resolve(persisted: true, ("DO_NOT_TRACK", "1")).Enabled).IsFalse();
    }

    [Test]
    public async Task Blank_env_values_are_ignored() {
        await Assert.That(Resolve(null, ("KCAP_TELEMETRY", ""), ("DO_NOT_TRACK", "")).Enabled).IsTrue();
    }

    [Test]
    public async Task Unparseable_kcap_telemetry_falls_through_to_default() {
        await Assert.That(Resolve(null, ("KCAP_TELEMETRY", "banana")).Enabled).IsTrue();
    }

    [Test]
    public async Task Reason_names_the_winning_source() {
        await Assert.That(Resolve(null, ("DO_NOT_TRACK", "1")).Reason).IsEqualTo("DO_NOT_TRACK");
        await Assert.That(Resolve(null, ("KCAP_TELEMETRY", "0")).Reason).IsEqualTo("KCAP_TELEMETRY");
        await Assert.That(Resolve(persisted: false).Reason).IsEqualTo("config");
        await Assert.That(Resolve().Reason).IsEqualTo("default");
    }

    static TelemetryDecision Unsaved(UnsavedConsent unsaved, bool? persisted = null, params (string Key, string? Value)[] env) =>
        TelemetrySettings.Resolve(env.ToDictionary(e => e.Key, e => e.Value), persisted, unsaved);

    [Test]
    public async Task No_choice_sends_nothing_in_the_local_edition_or_before_an_edition_is_chosen() {
        await Assert.That(Unsaved(UnsavedConsent.Withhold)).IsEqualTo(new TelemetryDecision(false, TelemetrySettings.LocalReason));
        await Assert.That(Unsaved(UnsavedConsent.Pending)).IsEqualTo(new TelemetryDecision(false, TelemetrySettings.NotChosenReason));
        await Assert.That(Unsaved(UnsavedConsent.Share)).IsEqualTo(new TelemetryDecision(true, TelemetrySettings.DefaultReason));
    }

    [Test]
    [Arguments(UnsavedConsent.Withhold)]
    [Arguments(UnsavedConsent.Pending)]
    public async Task A_saved_choice_and_the_environment_outrank_the_edition(UnsavedConsent unsaved) {
        await Assert.That(Unsaved(unsaved, persisted: true)).IsEqualTo(new TelemetryDecision(true, "config"));
        await Assert.That(Unsaved(unsaved, null, ("KCAP_TELEMETRY", "1")).Enabled).IsTrue();
        await Assert.That(Unsaved(unsaved, true, ("DO_NOT_TRACK", "1")).Enabled).IsFalse();
    }

    /// <summary>A dev build or a CI run sends nothing, over a saved opt-in and whatever the edition makes of no
    /// choice; only KCAP_TELEMETRY turns it on.</summary>
    [Test]
    [Arguments(true,  false, null, null, null, false, "dev build")]
    [Arguments(true,  false, true, null, null, false, "dev build")]
    [Arguments(true,  false, null, "1",  null, true,  "KCAP_TELEMETRY")]
    [Arguments(true,  false, null, "0",  null, false, "KCAP_TELEMETRY")]
    [Arguments(true,  false, null, null, "1",  false, "dev build")]
    [Arguments(false, true,  null, null, null, false, "ci")]
    [Arguments(false, true,  true, null, null, false, "ci")]
    [Arguments(false, true,  null, "1",  null, true,  "KCAP_TELEMETRY")]
    [Arguments(false, true,  null, null, "1",  false, "ci")]
    [Arguments(true,  true,  null, null, null, false, "dev build")]
    public async Task A_dev_build_or_ci_is_off_unless_kcap_telemetry_turns_it_on(
            bool devBuild, bool ci, bool? persisted, string? kcapTelemetry, string? doNotTrack, bool enabled, string reason) {
        var env = new Dictionary<string, string?> { ["KCAP_TELEMETRY"] = kcapTelemetry, ["DO_NOT_TRACK"] = doNotTrack };

        foreach (var unsaved in Enum.GetValues<UnsavedConsent>()) {
            var decision = TelemetrySettings.Resolve(env, persisted, unsaved, new TelemetryHost(devBuild, ci));
            await Assert.That(decision).IsEqualTo(new TelemetryDecision(enabled, reason));
        }
    }

    [Test]
    [Arguments(false, "1", true)]
    [Arguments(true, "0", false)]
    public async Task A_managed_choice_outranks_the_environment_and_the_saved_choice(bool managed, string kcapTelemetry, bool persisted) {
        var env = new Dictionary<string, string?> { ["KCAP_TELEMETRY"] = kcapTelemetry, ["DO_NOT_TRACK"] = "1" };

        var decision = TelemetrySettings.Resolve(env, persisted, configured: new TelemetryConfigured(managed));

        await Assert.That(decision).IsEqualTo(new TelemetryDecision(managed, TelemetrySettings.ManagedReason));
    }

    [Test]
    public async Task A_managed_telemetry_key_is_read_from_the_root() {
        using var config = new TempConfigRoot();
        config.Manage("""{"profiles":{"default":{"telemetry":false}}}""");

        await Assert.That(TelemetryConfigured.From(config.Root)).IsEqualTo(new TelemetryConfigured(false));
    }

    [Test]
    public async Task A_telemetry_key_in_the_users_own_config_is_not_read() {
        using var config = new TempConfigRoot();
        config.CreateFile("config.json", """{"version":3,"profiles":{"default":{"telemetry":false}}}""");

        await Assert.That(TelemetryConfigured.From(config.Root)).IsEqualTo(default(TelemetryConfigured));
    }
}
