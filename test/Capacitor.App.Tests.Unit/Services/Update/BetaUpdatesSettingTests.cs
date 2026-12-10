using Capacitor.App.Services;
using Capacitor.App.Services.Update;

namespace Capacitor.App.Tests.Unit.Services.Update;

/// <summary>A stable install records nothing and is never opted in; a beta install records its own answer, kept
/// apart from the user's choice, so the stable version an update later puts in place cannot drop it back.</summary>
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

    /// <summary>The update replaces the prerelease version the derivation read, so the answer has to outlive it:
    /// on the stable version it installs, this install still follows betas.</summary>
    [Test]
    public async Task A_derived_beta_answer_outlives_the_version_and_is_not_the_user_s_choice() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));

        await setting.RecordDerivedAsync(followsBeta: true);

        await Assert.That(setting.FollowsBeta).IsTrue();
        await Assert.That(setting.Choice).IsNull();
        var reloaded = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));
        await Assert.That(reloaded.FollowsBeta).IsTrue();
        await Assert.That(reloaded.Choice).IsNull();
    }

    /// A recorded `false` would read as the install's own answer, and a later beta install would never offer
    /// prereleases again.
    [Test]
    public async Task A_derived_stable_answer_records_nothing() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));

        await setting.RecordDerivedAsync(followsBeta: false);

        await Assert.That(setting.FollowsBeta).IsNull();
        await Assert.That((await new AppStateStore(path).LoadAsync()).BetaUpdatesDerived).IsNull();
    }

    [Test]
    public async Task A_recorded_choice_wins_over_the_derived_answer() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));
        await setting.SetAsync(false);

        await setting.RecordDerivedAsync(followsBeta: true);

        await Assert.That(setting.FollowsBeta).IsFalse();
        await Assert.That((await BetaUpdatesSetting.LoadAsync(new AppStateStore(path))).FollowsBeta).IsFalse();
    }

    /// Once the user has answered, the derivation is obsolete: a later beta install is theirs to opt into, not
    /// a leftover that overrides them.
    [Test]
    public async Task A_choice_clears_the_derived_answer() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var setting = await BetaUpdatesSetting.LoadAsync(new AppStateStore(path));
        await setting.RecordDerivedAsync(followsBeta: true);

        await setting.SetAsync(false);

        await Assert.That(setting.FollowsBeta).IsFalse();
        await Assert.That((await new AppStateStore(path).LoadAsync()).BetaUpdatesDerived).IsNull();
    }
}
