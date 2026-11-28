using Capacitor.Cli.Harness.Antigravity;

namespace Capacitor.Cli.Tests.Unit.Harness.Antigravity;

public class AntigravityAdcTrioTests {
    /// <summary>The credential path is gcloud's configuration directory plus the ADC file name, the
    /// directory being whatever <c>GcloudConfig.ConfigDir</c> resolved for the platform.</summary>
    [Test]
    public async Task The_credentials_path_is_the_adc_file_in_gcloud_config_dir() {
        using var tmp = new TempDir();
        var file = tmp.CreateFile(["gcloud", "application_default_credentials.json"], "{}");

        await Assert.That(AntigravityAdcTrio.ExistingCredentialsPath(tmp.PathTo("gcloud"))).IsEqualTo(file);
    }

    /// <summary>A path to a file that is not there would bake a half-configuration agy cannot use.</summary>
    [Test]
    public async Task No_file_or_no_config_dir_derives_nothing() {
        using var tmp = new TempDir();

        await Assert.That(AntigravityAdcTrio.ExistingCredentialsPath(tmp.PathTo("gcloud"))).IsNull();
        await Assert.That(AntigravityAdcTrio.ExistingCredentialsPath(null)).IsNull();
    }

    /// <summary>Where a hosted agy reaches its own sign-in, the flag would turn it away from that sign-in,
    /// so only an operator who exported the flag gets the rest filled in. Elsewhere ADC is the only way in.</summary>
    [Test]
    [Arguments(true, null, false)]
    [Arguments(true, "", false)]
    [Arguments(true, "0", false)]
    [Arguments(true, "1", true)]
    [Arguments(true, " 1 ", false)]
    [Arguments(false, null, true)]
    public async Task The_trio_is_derived_unasked_only_where_the_sign_in_is_unreachable(
            bool signInReachable, string? exportedFlag, bool derives) =>
        await Assert.That(AntigravityAdcTrio.Derives(signInReachable, exportedFlag)).IsEqualTo(derives);

    /// <summary>Where a hosted agy uses its own sign-in, a project exported for Gemini says nothing about
    /// agy, so it must not read as a partial trio. The flag is what puts agy on ADC.</summary>
    [Test]
    public async Task Where_the_sign_in_is_reachable_only_the_flag_makes_a_trio_worth_reporting() {
        var projectOnly = AntigravityAdcTrio.Status(
            new Dictionary<string, string> { ["GOOGLE_CLOUD_PROJECT"] = "p" }, signInReachable: true);
        await Assert.That(projectOnly.AnyPresent).IsFalse();

        // An empty flag is the operator refusing ADC, which leaves agy on its own sign-in.
        var refused = AntigravityAdcTrio.Status(
            new Dictionary<string, string> { ["AGY_ADC_AUTH"] = "", ["GOOGLE_CLOUD_PROJECT"] = "p" }, signInReachable: true);
        await Assert.That(refused.AnyPresent).IsFalse();

        // agy reads only the literal 1, so a padded value leaves it on its own sign-in.
        var padded = AntigravityAdcTrio.Status(
            new Dictionary<string, string> { ["AGY_ADC_AUTH"] = " 1 " }, signInReachable: true);
        await Assert.That(padded.AnyPresent).IsFalse();

        var flagOnly = AntigravityAdcTrio.Status(
            new Dictionary<string, string> { ["AGY_ADC_AUTH"] = "1" }, signInReachable: true);
        await Assert.That(flagOnly.AnyPresent).IsTrue();
        await Assert.That(flagOnly.Missing).IsEquivalentTo(new[] { "GOOGLE_CLOUD_PROJECT", "GOOGLE_APPLICATION_CREDENTIALS" });
    }

    [Test]
    public async Task AgyTrio_reports_complete_partial_and_absent() {
        var complete = AntigravityAdcTrio.Status(new Dictionary<string, string> {
            ["GOOGLE_CLOUD_PROJECT"] = "p", ["AGY_ADC_AUTH"] = "1",
            ["GOOGLE_APPLICATION_CREDENTIALS"] = "/adc.json",
        });
        await Assert.That(complete.AnyPresent).IsTrue();
        await Assert.That(complete.Missing).IsEmpty();

        var partial = AntigravityAdcTrio.Status(new Dictionary<string, string> {
            ["GOOGLE_CLOUD_PROJECT"] = "p",
        });
        await Assert.That(partial.AnyPresent).IsTrue();
        await Assert.That(partial.Missing).IsEquivalentTo(new[] { "AGY_ADC_AUTH=1", "GOOGLE_APPLICATION_CREDENTIALS" });

        var absent = AntigravityAdcTrio.Status(new Dictionary<string, string>());
        await Assert.That(absent.AnyPresent).IsFalse();
    }

    /// <summary>agy reads only the canonical project key, and only the literal 1 selects ADC auth —
    /// either substitute leaves a unit that cannot authenticate, which is the case the complete-trio
    /// confirmation must not be printed for.</summary>
    [Test]
    public async Task AgyTrio_refuses_the_id_spelling_and_a_disabled_flag() {
        var idSpelling = AntigravityAdcTrio.Status(new Dictionary<string, string> {
            ["GOOGLE_CLOUD_PROJECT_ID"] = "p", ["AGY_ADC_AUTH"] = "1",
            ["GOOGLE_APPLICATION_CREDENTIALS"] = "/adc.json",
        });
        await Assert.That(idSpelling.Missing).IsEquivalentTo(new[] { "GOOGLE_CLOUD_PROJECT" });

        var disabled = AntigravityAdcTrio.Status(new Dictionary<string, string> {
            ["GOOGLE_CLOUD_PROJECT"] = "p", ["AGY_ADC_AUTH"] = "0",
            ["GOOGLE_APPLICATION_CREDENTIALS"] = "/adc.json",
        });
        await Assert.That(disabled.AnyPresent).IsTrue();
        await Assert.That(disabled.Missing).IsEquivalentTo(new[] { "AGY_ADC_AUTH=1" });
    }

    /// <summary>agy bills the ADC file's quota project rather than <c>GOOGLE_CLOUD_PROJECT</c>, so only a
    /// quota project that names a different one is reported; anything unreadable reports nothing.</summary>
    [Test]
    [Arguments("{\"quota_project_id\":\"unbilled\"}", "unbilled")]
    [Arguments("{\"quota_project_id\":\"p\"}", null)]
    [Arguments("{\"quota_project_id\":\"\"}", null)]
    [Arguments("{\"type\":\"authorized_user\"}", null)]
    [Arguments("not json", null)]
    public async Task A_quota_project_other_than_the_project_is_reported(string adc, string? expected) {
        using var tmp = new TempDir();
        var file = tmp.CreateFile(["adc.json"], adc);

        var mismatch = AntigravityAdcTrio.MismatchedQuotaProject(new Dictionary<string, string> {
            ["GOOGLE_CLOUD_PROJECT"] = "p", ["GOOGLE_APPLICATION_CREDENTIALS"] = file,
        });

        await Assert.That(mismatch).IsEqualTo(expected);
    }

    [Test]
    public async Task A_missing_credentials_file_or_project_reports_no_quota_mismatch() {
        using var tmp = new TempDir();
        var file = tmp.CreateFile(["adc.json"], "{\"quota_project_id\":\"unbilled\"}");

        await Assert.That(AntigravityAdcTrio.MismatchedQuotaProject(new Dictionary<string, string> {
            ["GOOGLE_CLOUD_PROJECT"] = "p", ["GOOGLE_APPLICATION_CREDENTIALS"] = tmp.PathTo("absent.json"),
        })).IsNull();
        await Assert.That(AntigravityAdcTrio.MismatchedQuotaProject(new Dictionary<string, string> {
            ["GOOGLE_APPLICATION_CREDENTIALS"] = file,
        })).IsNull();
    }

    /// <summary>gcloud's <c>set-quota-project</c> rewrites only its own ADC file, so it is offered only
    /// when the unit carries that file.</summary>
    [Test]
    public async Task The_quota_remedy_names_gcloud_only_for_gcloud_own_adc_file() {
        await Assert.That(AntigravityAdcTrio.QuotaProjectRemedy("/g/adc.json", "/g/adc.json", "p"))
            .IsEqualTo("run `gcloud auth application-default set-quota-project p`");
        await Assert.That(AntigravityAdcTrio.QuotaProjectRemedy("/custom/sa.json", "/g/adc.json", "p"))
            .IsEqualTo("set \"quota_project_id\" to \"p\" in /custom/sa.json");
        await Assert.That(AntigravityAdcTrio.QuotaProjectRemedy("/custom/sa.json", null, "p"))
            .IsEqualTo("set \"quota_project_id\" to \"p\" in /custom/sa.json");
    }
}
