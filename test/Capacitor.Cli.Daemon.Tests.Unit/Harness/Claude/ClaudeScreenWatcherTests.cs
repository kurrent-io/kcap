using System.Text;
using Capacitor.Cli.Daemon.Harness.Claude;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// Pins the sign-in watch as the read loop feeds it: chunk by chunk, through the emulated screen.
public class ClaudeScreenWatcherTests {
    const string Clear = "\e[2J\e[H";
    static readonly string Rule = new string('─', 40) + "\n";

    static byte[] Chunk(string text) => Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n"));

    [Test]
    public async Task A_chunk_ending_after_the_picker_heading_does_not_end_a_requested_sign_in() {
        var watcher = new ClaudeScreenWatcher();

        watcher.Observe(Chunk(Clear + "Login reached its time limit · Please run /login\n\n" + Rule + "❯ \n" + Rule));
        watcher.SignIn.Claim(watcher.SignIn.Confirm()!);
        var picker = watcher.Observe(Chunk(Clear + "Select login method:\n\n" +
            "❯ 1. Claude account with subscription · Individual, Team, or Enterprise\n" +
            "  2. Anthropic Console account · API usage billing\n")).SignInKeys;
        watcher.SignIn.Claim(picker!);

        var partial = watcher.Observe(Chunk(Clear + "Select login method:\n"));
        var success = watcher.Observe(Chunk(Clear + "Login successful. Press Enter to continue…\n"));

        await Assert.That(partial.SignedOut).IsTrue();
        await Assert.That(success.SignInKeys is { } keys ? Encoding.ASCII.GetString(keys) : null).IsEqualTo("\r");
    }
}
