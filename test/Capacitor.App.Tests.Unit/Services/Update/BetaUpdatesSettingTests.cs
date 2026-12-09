using Capacitor.App.Services;
using Capacitor.App.Services.Update;

namespace Capacitor.App.Tests.Unit.Services.Update;

public class BetaUpdatesSettingTests {
    [Test]
    public async Task No_choice_is_null_and_a_choice_survives_a_reload() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));
        await Assert.That(setting.Choice).IsNull();

        await setting.SetAsync(true);

        var reloaded = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));
        await Assert.That(reloaded.Choice).IsTrue();
    }

    /// <summary>A beta install records the answer it derived, so the next update reads a choice instead of
    /// re-deriving it from the version that update is about to replace.</summary>
    [Test]
    public async Task A_derived_beta_answer_is_recorded_and_survives_a_reload() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));

        await setting.RecordDerivedAsync(followsBeta: true);

        await Assert.That(setting.Choice).IsTrue();
        await Assert.That((await BetaUpdatesSetting.LoadAsync(new AppStateStore(path))).Choice).IsTrue();
    }

    /// A stored `false` reads as the user's own choice, and a later beta install would never offer prereleases again.
    [Test]
    public async Task A_derived_stable_answer_records_nothing() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));

        await setting.RecordDerivedAsync(followsBeta: false);

        await Assert.That(setting.Choice).IsNull();
        await Assert.That((await BetaUpdatesSetting.LoadAsync(new AppStateStore(path))).Choice).IsNull();
    }

    [Test]
    public async Task A_recorded_choice_wins_over_the_derived_answer() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));
        await setting.SetAsync(false);

        await setting.RecordDerivedAsync(followsBeta: true);

        await Assert.That(setting.Choice).IsFalse();
        await Assert.That((await BetaUpdatesSetting.LoadAsync(new AppStateStore(path))).Choice).IsFalse();
    }
}
