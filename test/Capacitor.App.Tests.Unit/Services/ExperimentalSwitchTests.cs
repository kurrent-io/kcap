using Capacitor.App.Services;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Tests.Unit.Services;

/// The switch reads the shared store each time, so a change made elsewhere applies at the next ask.
public class ExperimentalSwitchTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static readonly ExperimentalFeature Feature = ExperimentalFeatures.ChatMarks;
    static readonly string Id = Feature.Id;

    [Test]
    public async Task A_profile_that_never_set_it_reads_off() =>
        await Assert.That(new ExperimentalSwitch(new ExperimentalSettingsStore(Config.Root), "work", Feature).IsOn).IsFalse();

    [Test]
    public async Task A_change_to_the_store_reads_back_at_the_next_ask() {
        var store = new ExperimentalSettingsStore(Config.Root);
        var sut = new ExperimentalSwitch(store, "work", Feature);

        await store.SetAsync("work", Id, true, CancellationToken.None);
        await Assert.That(sut.IsOn).IsTrue();

        await store.SetAsync("work", Id, false, CancellationToken.None);
        await Assert.That(sut.IsOn).IsFalse();
    }

    [Test]
    public async Task A_switch_saved_from_another_profile_applies_with_or_without_a_profile() {
        var store = new ExperimentalSettingsStore(Config.Root);
        await store.SetAsync("other", Id, true, CancellationToken.None);

        await Assert.That(new ExperimentalSwitch(store, "work", Feature).IsOn).IsTrue();
        await Assert.That(new ExperimentalSwitch(store, null, Feature).IsOn).IsTrue();

        await store.SetAsync("other", ExperimentalFeatures.UnifiedPullRequestReader.Id, false, CancellationToken.None);
        await Assert.That(new ExperimentalSwitch(store, null, ExperimentalFeatures.UnifiedPullRequestReader).IsOn).IsFalse();
    }

    [Test]
    public async Task An_unreadable_store_reads_off() {
        var store = new ExperimentalSettingsStore(Config.Root);
        await File.WriteAllTextAsync(store.Path, "{ not json");

        await Assert.That(new ExperimentalSwitch(store, "work", Feature).IsOn).IsFalse();
    }

    /// Nobody chose anything in either case, so the app shows what a fresh install shows.
    [Test]
    public async Task A_feature_on_by_default_stays_on_without_a_profile_or_a_readable_store() {
        var onByDefault = ExperimentalFeatures.UnifiedPullRequestReader;
        var store = new ExperimentalSettingsStore(Config.Root);
        await Assert.That(new ExperimentalSwitch(store, null, onByDefault).IsOn).IsTrue();

        await File.WriteAllTextAsync(store.Path, "{ not json");
        await Assert.That(new ExperimentalSwitch(store, "work", onByDefault).IsOn).IsTrue();
    }

    [Test]
    public async Task An_unreadable_revision_preserves_the_last_value_and_retries_the_read() {
        var store = new ExperimentalSettingsStore(Config.Root);
        var sut = new ExperimentalSwitch(store, "work", ExperimentalFeatures.CodexAppServer);
        await Assert.That(sut.IsOn).IsTrue();

        const string disabled = """{"work":{"codex-app-server":false}}""";
        await File.WriteAllTextAsync(store.Path, new string('x', disabled.Length));
        var written = File.GetLastWriteTimeUtc(store.Path);

        await Assert.That(sut.IsOn).IsTrue();

        await File.WriteAllTextAsync(store.Path, disabled);
        File.SetLastWriteTimeUtc(store.Path, written);
        await Assert.That(sut.IsOn).IsFalse();
    }
}
