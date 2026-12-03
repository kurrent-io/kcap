using Capacitor.Cli.Daemon.Harness.Claude;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// <summary>The keys that accept Claude's workspace-trust dialog, read off the screen: down to "Yes", then Enter, once.</summary>
public class ClaudeTrustDialogAnswererTests {
    /// <summary>Claude 2.1.309's dialog as the live run's terminal showed it: no numbers, "No, exit" first and focused.</summary>
    internal static string Current(bool onYes) => string.Join('\n',
        " Accessing workspace:",
        "",
        " /repo/.capacitor/worktrees/wavy-drum",
        "",
        " Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open",
        " source project, or work from your team). If not, take a moment to review what's in this folder first.",
        "",
        " Claude Code'll be able to read, edit, and execute files here.",
        "",
        " Security guide",
        "",
        onYes ? "   No, exit" : " ❯ No, exit",
        onYes ? " ❯ Yes, I trust this folder" : "   Yes, I trust this folder",
        "",
        " Enter to confirm · Esc to exit");

    /// <summary>The older layout: numbered, "Yes, proceed" first.</summary>
    const string Older = """
         Do you trust the files in this folder?

         /repo/.capacitor/worktrees/wavy-drum

         ❯ 1. Yes, proceed
           2. No, exit

         Enter to confirm · Esc to exit
        """;

    [Test]
    public async Task The_current_dialog_moves_to_yes_then_confirms_once() {
        var answerer = new ClaudeTrustDialogAnswerer();

        await Assert.That(answerer.Next(Current(onYes: false))).IsEqualTo("ArrowDown");
        await Assert.That(answerer.Next(Current(onYes: false))).IsNull();
        await Assert.That(answerer.Next(Current(onYes: true))).IsEqualTo("Enter");
        await Assert.That(answerer.Next(Current(onYes: true))).IsNull();
        await Assert.That(answerer.Next(Current(onYes: false))).IsNull();
    }

    [Test]
    public async Task The_older_dialog_confirms_its_focused_yes() =>
        await Assert.That(new ClaudeTrustDialogAnswerer().Next(Older)).IsEqualTo("Enter");

    /// <summary>Only the trust dialog: the Bypass-Permissions consent and any other menu are the user's to answer.</summary>
    [Test]
    [Arguments(" WARNING: Claude Code running in Bypass Permissions mode\n\n ❯ 1. No, exit\n   2. Yes, I accept\n\n Enter to confirm · Esc to exit")]
    [Arguments(" Allow external CLAUDE.md file imports?\n\n ❯ No, disable external imports\n   Yes, allow external imports\n\n Enter to confirm · Esc to cancel")]
    [Arguments("> Yes, I trust this folder was in the prompt\n")]
    public async Task No_other_screen_is_answered(string screen) =>
        await Assert.That(new ClaudeTrustDialogAnswerer().Next(screen)).IsNull();
}
