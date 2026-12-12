using System.Text;
using Capacitor.Cli.Daemon.Harness.Claude;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// Pins the sign-in watch: the lapsed-sign-in marker arms it, the subscription row is chosen by its
/// digit, and the success screen is acknowledged once. Nothing is sent without the marker.
public class ClaudeSignInWatchTests {
    const string Marker = "Login reached its time limit · Please run /login";

    const string Picker =
        "Select login method:\n\n" +
        "❯ 1. Claude account with subscription · Individual, Team, or Enterprise\n" +
        "  2. Anthropic Console account · API usage billing\n" +
        "  3. 3rd-party platform · Bedrock, Microsoft Foundry, Google Vertex AI\n";

    static string? Keys(byte[]? keys) => keys is null ? null : Encoding.UTF8.GetString(keys);

    [Test]
    public async Task Without_the_marker_nothing_is_sent() {
        var watch = new ClaudeSignInWatch();

        await Assert.That(Keys(watch.Observe(Picker))).IsNull();
        await Assert.That(watch.SignedOut).IsFalse();
    }

    [Test]
    public async Task The_marker_arms_the_watch_and_the_subscription_row_is_chosen_by_its_digit() {
        var watch = new ClaudeSignInWatch();

        await Assert.That(Keys(watch.Observe(Marker))).IsNull();
        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsEqualTo("1");
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();
    }

    [Test]
    public async Task A_reworded_subscription_row_still_matches_and_its_own_digit_is_sent() {
        var watch = new ClaudeSignInWatch();
        const string Reworded =
            "1. Console account · API billing\n" +
            "2. Your Claude subscription plan\n";

        watch.Observe(Marker);

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Reworded))).IsEqualTo("2");
    }

    [Test]
    public async Task The_success_screen_is_acknowledged_once_and_clears_the_sign_in() {
        var watch = new ClaudeSignInWatch();
        const string Succeeded = "Login successful. Press Enter to continue…";

        watch.Observe(Marker);
        watch.Observe(Marker + "\n" + Picker);

        await Assert.That(Keys(watch.Observe(Succeeded))).IsEqualTo("\r");
        await Assert.That(watch.SignedOut).IsFalse();
        await Assert.That(Keys(watch.Observe(Succeeded))).IsNull();
    }

    [Test]
    public async Task Once_the_marker_leaves_the_screen_a_new_marker_arms_the_watch_again() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Observe("ordinary output");

        await Assert.That(watch.SignedOut).IsFalse();
        watch.Observe(Marker);
        await Assert.That(watch.SignedOut).IsTrue();
    }
}
