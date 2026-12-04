using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Tests.Unit.ViewModels;

[NotInParallel("AvaloniaSession")]
public class AppearanceSettingsViewModelTests {
    [TempDir] public required TempDir Tmp { get; init; }

    /// A scale is a number, so it sends the setting alone.
    [Test]
    public Task Changing_the_scale_reports_the_setting_without_its_value() => AvaloniaSession.RunOnUiAsync(async () => {
        using var probe = new UsageProbe();
        var setting = await UiScaleSetting.LoadAsync(new AppStateStore(Tmp.PathTo("state.json")));
        using var vm = new AppearanceSettingsViewModel(setting, usage: probe.Usage);

        await vm.LargerCommand.Execute().ToTask();
        await vm.ResetCommand.Execute().ToTask();

        await Assert.That(probe.Values("settings_changed", "setting")).IsEquivalentTo(["ui_scale", "ui_scale"]);
        await Assert.That(probe.Values("settings_changed", "value")).IsEquivalentTo([UsageProbe.Absent, UsageProbe.Absent]);
    });
}
