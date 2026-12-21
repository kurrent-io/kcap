using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Tests.Unit.Config;

public class ExperimentalSettingsStoreTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    // Lazy: injection happens after construction.
    ExperimentalSettingsStore Store => field ??= new ExperimentalSettingsStore(Config.Root);

    string FilePath => Config.PathTo(ExperimentalSettingsStore.FileName);

    [Test]
    public async Task Missing_file_reads_every_feature_off() {
        var read = Store.Load("default");

        await Assert.That(read.Readable).IsTrue();
        await Assert.That(read.IsEnabled("codex-app-server")).IsFalse();
    }


    [Test]
    public async Task Set_then_load_round_trips_per_profile() {
        await Assert.That(await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None)).IsTrue();

        await Assert.That(Store.Load("default").IsEnabled("codex-app-server")).IsTrue();
        await Assert.That(Store.Load("work").IsEnabled("codex-app-server")).IsFalse();
    }

    [Test]
    public async Task Set_waits_for_the_lock_off_the_calling_thread() {
        Task<bool> set;
        using (Config.Root.AcquireLock(ExperimentalSettingsStore.FileName)) {
            set = Store.SetAsync("default", "codex-app-server", true, CancellationToken.None);
            await Task.Delay(100);
            await Assert.That(set.IsCompleted).IsFalse();
        }

        await Assert.That(await set).IsTrue();
        await Assert.That(Store.Load("default").IsEnabled("codex-app-server")).IsTrue();
    }

    /// <summary>A reader holding the file open, as the daemon's watcher and the app's re-read do, does not
    /// refuse a save. Windows refuses a plain move over an open file, so only that leg can fail.</summary>
    [Test]
    public async Task A_reader_holding_the_file_does_not_refuse_a_save() {
        await Store.SetAsync("default", "codex-app-server", false, CancellationToken.None);
        await using var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        await Assert.That(await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None)).IsTrue();
        await Assert.That(Store.Load("default").IsEnabled("codex-app-server")).IsTrue();
    }

    [Test]
    public async Task Set_preserves_unknown_profiles_and_ids() {
        await File.WriteAllTextAsync(FilePath, """{"work":{"future-x":true},"default":{"future-y":false}}""");

        await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None);

        var root = JsonNode.Parse(await File.ReadAllTextAsync(FilePath))!.AsObject();
        await Assert.That((bool)root["work"]!["future-x"]!).IsTrue();
        await Assert.That((bool)root["default"]!["future-y"]!).IsFalse();
        await Assert.That((bool)root["default"]!["codex-app-server"]!).IsTrue();
    }

    [Test]
    [Arguments("""{"default":""")]
    [Arguments("")]
    [Arguments("  \n")]
    [Arguments("""{"default":{"codex-app-server":true},"default":{}}""")]
    [Arguments("""{"default":{"codex-app-server":true,"codex-app-server":false}}""")]
    public async Task Unreadable_file_reads_off_with_a_problem_and_is_never_overwritten(string content) {
        await File.WriteAllTextAsync(FilePath, content);
        var before = await File.ReadAllBytesAsync(FilePath);

        var read = Store.Load("default");
        var set = await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None);
        var setAppWide = await Store.SetAsync("default", "chat-marks", true, CancellationToken.None);
        var adopted = await Store.AdoptAppWideAsync("default", CancellationToken.None);

        await Assert.That(setAppWide).IsFalse();
        await Assert.That(adopted).IsFalse();
        await Assert.That(read.Readable).IsFalse();
        await Assert.That(read.Problem).IsNotNull();
        await Assert.That(read.IsEnabled("codex-app-server")).IsFalse();
        await Assert.That(set).IsFalse();
        await Assert.That(await File.ReadAllBytesAsync(FilePath)).IsEquivalentTo(before);
    }

    [Test]
    public async Task A_desktop_only_feature_saved_from_one_profile_applies_to_every_profile() {
        await Store.SetAsync("work", "chat-marks", true, CancellationToken.None);

        await Assert.That(Store.Load("work").IsEnabled("chat-marks")).IsTrue();
        await Assert.That(Store.Load("home").IsEnabled("chat-marks")).IsTrue();
        await Assert.That(Store.Load("home").IsSet("chat-marks")).IsTrue();
    }

    [Test]
    public async Task A_profile_feature_stays_per_profile_beside_app_wide_ones() {
        await Store.SetAsync("work", "chat-marks", true, CancellationToken.None);
        await Store.SetAsync("work", "codex-app-server", false, CancellationToken.None);

        await Assert.That(Store.Load("work").IsSet("codex-app-server")).IsTrue();
        await Assert.That(Store.Load("home").IsSet("codex-app-server")).IsFalse();
    }

    /// <summary>Files from before desktop-only features were app-wide keep reading as they did.</summary>
    [Test]
    public async Task Before_the_app_section_exists_desktop_only_features_read_from_the_profile() {
        await File.WriteAllTextAsync(FilePath, """{"work":{"chat-marks":true},"home":{"chat-marks":false}}""");

        await Assert.That(Store.Load("work").IsEnabled("chat-marks")).IsTrue();
        await Assert.That(Store.Load("home").IsEnabled("chat-marks")).IsFalse();
        await Assert.That(Store.Load("work").AppWide).IsFalse();

        await Store.AdoptAppWideAsync("work", CancellationToken.None);

        await Assert.That(Store.Load("home").AppWide).IsTrue();
    }

    [Test]
    public async Task The_first_app_wide_save_keeps_the_profiles_other_desktop_only_switches() {
        await File.WriteAllTextAsync(FilePath, """{"work":{"chat-marks":true,"codex-app-server":false}}""");

        await Store.SetAsync("work", "in-app-pages", true, CancellationToken.None);

        var home = Store.Load("home");
        await Assert.That(home.IsEnabled("chat-marks")).IsTrue();
        await Assert.That(home.IsEnabled("in-app-pages")).IsTrue();
        await Assert.That(home.IsSet("codex-app-server")).IsFalse();
    }

    [Test]
    public async Task Adopting_takes_the_opened_profiles_switches_for_every_profile() {
        await File.WriteAllTextAsync(FilePath, """{"work":{"chat-marks":true},"home":{"chat-marks":false,"simplified-sidebar":true}}""");

        await Assert.That(await Store.AdoptAppWideAsync("work", CancellationToken.None)).IsTrue();

        var home = Store.Load("home");
        await Assert.That(home.IsEnabled("chat-marks")).IsTrue();
        await Assert.That(home.IsSet("simplified-sidebar")).IsFalse();
    }

    [Test]
    public async Task Adopting_again_keeps_the_app_wide_switches() {
        await File.WriteAllTextAsync(FilePath, """{"/app":{"chat-marks":true},"home":{"chat-marks":false}}""");

        await Store.AdoptAppWideAsync("home", CancellationToken.None);

        await Assert.That(Store.Load("home").IsEnabled("chat-marks")).IsTrue();
    }

    [Test]
    public async Task Adopting_with_nothing_saved_creates_no_file() {
        await Assert.That(await Store.AdoptAppWideAsync("work", CancellationToken.None)).IsTrue();

        await Assert.That(File.Exists(FilePath)).IsFalse();
    }

    [Test]
    public async Task Fingerprint_without_a_write_is_stable() {
        await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None);

        await Assert.That(Store.Fingerprint()).IsEqualTo(Store.Fingerprint());
    }

    [Test]
    public async Task Fingerprint_changes_when_the_file_is_created() {
        var missing = Store.Fingerprint();

        await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None);

        await Assert.That(Store.Fingerprint()).IsNotEqualTo(missing);
    }

    [Test]
    public async Task Fingerprint_changes_when_the_file_is_deleted() {
        await Store.SetAsync("default", "codex-app-server", true, CancellationToken.None);
        var present = Store.Fingerprint();

        File.Delete(FilePath);

        await Assert.That(Store.Fingerprint()).IsNotEqualTo(present);
    }

    [Test]
    public async Task Fingerprint_changes_when_a_save_rewrites_the_file() {
        await Store.SetAsync("default", "codex-app-server", false, CancellationToken.None);
        var before = Store.Fingerprint();

        await Store.SetAsync("work", "codex-app-server", true, CancellationToken.None);

        await Assert.That(Store.Fingerprint()).IsNotEqualTo(before);
    }

    [Test]
    public async Task Non_boolean_value_reads_as_off() {
        await File.WriteAllTextAsync(FilePath, """{"default":{"codex-app-server":"yes"}}""");

        var read = Store.Load("default");

        await Assert.That(read.Readable).IsTrue();
        await Assert.That(read.IsEnabled("codex-app-server")).IsFalse();
    }

    [Test]
    public async Task Find_is_case_sensitive() {
        await Assert.That(ExperimentalFeatures.Find("codex-app-server")).IsEqualTo(ExperimentalFeatures.CodexAppServer);
        await Assert.That(ExperimentalFeatures.Find("Codex-App-Server")).IsNull();
        await Assert.That(ExperimentalFeatures.All).Contains(ExperimentalFeatures.CodexAppServer);
    }

    [Test]
    public async Task In_app_pages_is_a_desktop_app_feature_on_by_default_and_can_be_disabled() {
        var feature = ExperimentalFeatures.InAppPages;
        await Assert.That(ExperimentalFeatures.Find("in-app-pages")).IsEqualTo(feature);
        await Assert.That(feature.DesktopAppOnly).IsTrue();
        await Assert.That(feature.OnByDefault).IsTrue();
        await Assert.That(ExperimentalFeatures.CodexAppServer.DesktopAppOnly).IsFalse();
        await Assert.That(ExperimentalSettingsRead.Empty.IsOn(feature)).IsTrue();

        await Store.SetAsync("work", feature.Id, false, CancellationToken.None);
        await Assert.That(Store.Load("work").IsOn(feature)).IsFalse();
    }

    [Test]
    public async Task Unified_pull_request_reader_is_on_by_default_and_can_be_disabled() {
        var feature = ExperimentalFeatures.UnifiedPullRequestReader;
        await Assert.That(ExperimentalFeatures.Find("unified-pull-request-reader")).IsEqualTo(feature);
        await Assert.That(feature.DesktopAppOnly).IsTrue();
        await Assert.That(feature.OnByDefault).IsTrue();
        await Assert.That(ExperimentalSettingsRead.Empty.IsOn(feature)).IsTrue();

        await Store.SetAsync("work", feature.Id, false, CancellationToken.None);
        await Assert.That(Store.Load("work").IsOn(feature)).IsFalse();
    }
}
