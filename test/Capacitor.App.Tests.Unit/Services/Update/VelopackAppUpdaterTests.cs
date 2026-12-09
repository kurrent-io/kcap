using Capacitor.App.Services.Update;

namespace Capacitor.App.Tests.Unit.Services.Update;

/// <summary>
/// What an install follows while the user has recorded no beta choice: the channel it was installed from, or
/// the version it is running. Only the channel survives an update that replaces the version, which is why the
/// answer is written down at the first launch rather than re-derived on each one.
/// </summary>
public class VelopackAppUpdaterTests {
    [Test]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    [Arguments(false, false, false)]
    public async Task An_install_follows_beta_from_its_channel_or_its_version(bool nonDefaultChannel, bool prerelease, bool follows) =>
        await Assert.That(VelopackAppUpdater.FollowsBeta(nonDefaultChannel, prerelease)).IsEqualTo(follows);
}
