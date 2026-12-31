using Capacitor.App.ViewModels;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class RailPullRequestFitTests {
    /// Chips of 48, a count of 20 and gaps of 6: three chips and the count need 182, three alone 156.
    [Test]
    [Arguments(200, 5, 3)]
    [Arguments(182, 5, 3)]
    [Arguments(181, 5, 2)]
    [Arguments(156, 3, 3)]
    [Arguments(150, 3, 2)]
    [Arguments(10, 5, 1)]
    [Arguments(0, 1, 1)]
    public async Task Count_fits_the_room(double room, int total, int expected) =>
        await Assert.That(RailPullRequestFit.Count(
            Enumerable.Repeat(48.0, Math.Min(3, total)).ToArray(), 20, 6, room, total)).IsEqualTo(expected);
}
