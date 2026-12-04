using Capacitor.Cli.Core.Config;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.Config;

public class ManagedSourceTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test, RunOn(OS.MacOs)]
    public async Task A_configuration_profile_with_date_and_data_values_still_manages_its_keys() {
        var plist = Tmp.CreateFile("profile.plist", PlistJsonTests.WithDateAndData);

        var managed = ManagedSource.At(Tmp.PathTo("missing.json"), plist).Load();

        await Assert.That(managed.ManagesProfileKey("default", "server_url")).IsTrue();
        await Assert.That(managed.AllKeys).IsEquivalentTo(["profiles.default.server_url", "profiles.default.git_hook", "profiles.default.excluded_repos"]);
    }

    [Test, NotInParallel]
    public async Task A_source_that_cannot_be_read_is_warned_about_once() {
        using var stderr = ConsoleOutput.StartErrorCapture();
        var source = ManagedSource.At(Tmp.CreateFile(ManagedSource.FileName, "{ not json"));

        source.Load();
        source.Load();
        var settings = source.Load();

        await Assert.That(settings.IsEmpty).IsTrue();
        await Assert.That(stderr.GetCapturedError().Split("Warning: ignoring managed settings").Length - 1).IsEqualTo(1);
    }
}
