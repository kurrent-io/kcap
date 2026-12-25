using System.Text;
using Capacitor.Cli.Daemon.Harness.Claude;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// Pins the sign-in watch: nothing is typed until the user asks, the request types /login, the subscription row is
/// chosen by its digit, the success screen is acknowledged once, and a key is only written while the screen it
/// answers is still up.
public class ClaudeSignInWatchTests {
    const string Marker    = "Login reached its time limit · Please run /login";
    const string Succeeded = "Login successful. Press Enter to continue…";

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
        await Assert.That(Keys(watch.Confirm())).IsNull();
        await Assert.That(watch.SignedOut).IsFalse();
    }

    [Test]
    public async Task Nothing_is_typed_until_the_user_asks() {
        var watch = new ClaudeSignInWatch();

        await Assert.That(Keys(watch.Observe(Marker))).IsNull();
        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();
    }

    [Test]
    public async Task The_user_asking_types_the_login_and_the_picker_it_opens_gets_the_subscription_digit() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);

        await Assert.That(Keys(watch.Confirm())).IsEqualTo("/login\r");
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsEqualTo("1");
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();
    }

    [Test]
    public async Task A_click_after_the_picker_appeared_answers_it() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();

        await Assert.That(Keys(watch.Confirm())).IsEqualTo("1");
    }

    [Test]
    public async Task A_reworded_subscription_row_still_matches_and_its_own_digit_is_sent() {
        var watch = new ClaudeSignInWatch();
        const string Reworded =
            "1. Console account · API billing\n" +
            "2. Your Claude subscription plan\n";

        watch.Observe(Marker);
        watch.Confirm();

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Reworded))).IsEqualTo("2");
    }

    [Test]
    public async Task The_success_screen_is_acknowledged_once_and_the_sign_in_holds_until_claude_leaves_it() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Confirm();
        watch.Observe(Marker + "\n" + Picker);

        await Assert.That(Keys(watch.Observe(Succeeded))).IsEqualTo("\r");
        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(Keys(watch.Observe(Succeeded))).IsNull();
        await Assert.That(watch.SignedOut).IsTrue();

        watch.Observe("back at the prompt");
        await Assert.That(watch.SignedOut).IsFalse();
    }

    [Test]
    public async Task A_key_is_accepted_only_while_the_screen_it_answers_is_up() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));

        await Assert.That(watch.Accepts(digit)).IsTrue();

        watch.Observe("the user typed something and the picker moved on");

        await Assert.That(watch.Accepts(digit)).IsFalse();
    }

    [Test]
    public async Task A_written_key_is_not_accepted_again() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Claim(digit);

        await Assert.That(watch.Accepts(digit)).IsFalse();
    }

    [Test]
    public async Task A_refused_subscription_key_is_offered_again_on_the_next_picker() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Claim(digit);
        watch.Refused(digit);

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsEqualTo("1");
    }

    [Test]
    public async Task A_refused_enter_is_offered_again_while_the_success_screen_stays_up() {
        var watch = new ClaudeSignInWatch();
        var enter = Encoding.UTF8.GetBytes("\r");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Succeeded));
        watch.Claim(enter);
        watch.Refused(enter);

        await Assert.That(Keys(watch.Observe(Succeeded))).IsEqualTo("\r");
    }

    [Test]
    public async Task A_refused_enter_stays_acceptable_without_a_new_observation() {
        var watch = new ClaudeSignInWatch();
        var enter = Encoding.UTF8.GetBytes("\r");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Succeeded));
        watch.Claim(enter);
        watch.Refused(enter);

        await Assert.That(watch.Accepts(enter)).IsTrue();
    }

    [Test]
    public async Task An_enter_that_lands_on_a_retry_is_not_sent_again() {
        var watch = new ClaudeSignInWatch();
        var enter = Encoding.UTF8.GetBytes("\r");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Succeeded));
        watch.Claim(enter);
        watch.Refused(enter);
        watch.Claim(enter);

        await Assert.That(Keys(watch.Observe(Succeeded))).IsNull();
        await Assert.That(watch.SignedOut).IsTrue();
    }

    [Test]
    public async Task A_blank_snapshot_during_the_success_redraw_keeps_the_sign_in_held() {
        var watch = new ClaudeSignInWatch();
        var enter = Encoding.UTF8.GetBytes("\r");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Succeeded));
        watch.Observe("", midRedraw: true);

        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(watch.Accepts(enter)).IsTrue();
    }

    [Test]
    public async Task A_blank_or_mid_redraw_snapshot_does_not_end_the_watch_before_the_success_screen() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Observe("", midRedraw: true);
        watch.Observe("Select login method:\n", midRedraw: true);

        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(Keys(watch.Observe(Succeeded))).IsEqualTo("\r");
    }

    [Test]
    public async Task A_queued_subscription_key_survives_the_marker_scrolling_off() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Observe(Picker);

        await Assert.That(watch.Accepts(digit)).IsTrue();
    }

    [Test]
    public async Task A_queued_login_is_dropped_once_the_marker_leaves() {
        var watch = new ClaudeSignInWatch();
        var login = Encoding.UTF8.GetBytes("/login\r");

        watch.Observe(Marker);
        watch.Confirm();
        watch.Observe(Marker + "\nsomething else");
        watch.Observe("Please wait");

        await Assert.That(watch.Accepts(login)).IsFalse();
    }

    [Test]
    public async Task A_repeated_request_after_the_login_was_typed_does_not_type_it_again() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        var login = watch.Confirm()!;
        watch.Claim(login);

        await Assert.That(Keys(watch.Confirm())).IsNull();
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsEqualTo("1");
    }

    [Test]
    public async Task A_request_after_the_user_left_the_login_screens_types_the_login_again() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Claim(watch.Confirm()!);
        watch.Claim(watch.Observe(Marker + "\n" + Picker)!);
        watch.Observe(Marker);

        await Assert.That(Keys(watch.Confirm())).IsEqualTo("/login\r");
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsEqualTo("1");
    }

    [Test]
    public async Task A_login_the_user_opens_after_leaving_the_requested_one_is_left_to_them() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Claim(watch.Confirm()!);
        watch.Claim(watch.Observe(Marker + "\n" + Picker)!);
        watch.Observe(Marker);

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();
    }

    [Test]
    public async Task A_request_while_a_dialog_holds_the_screen_types_nothing() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker + "\nDo you want to proceed?\n❯ 1. Yes\n  2. No\n", atPrompt: false);

        await Assert.That(Keys(watch.Confirm())).IsNull();
    }

    [Test]
    public async Task A_login_write_that_fails_after_the_sign_in_ended_is_not_retried() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        var login = watch.Confirm()!;
        watch.Claim(login);
        watch.Observe("> ");
        watch.Observe(Marker);
        watch.Refused(login);

        await Assert.That(watch.Accepts(login)).IsFalse();
    }

    [Test]
    public async Task A_queued_login_is_dropped_once_a_dialog_replaces_the_prompt() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        var login = watch.Confirm()!;
        watch.Observe(Marker + "\nDo you want to proceed?\n❯ 1. Yes\n  2. No\n", atPrompt: false);

        await Assert.That(watch.Claim(login)).IsFalse();
    }

    [Test]
    public async Task A_login_the_user_opens_after_leaving_a_picker_they_asked_on_is_left_to_them() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker + "\n" + Picker);
        watch.Claim(watch.Confirm()!);
        watch.Observe(Marker);

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();
        await Assert.That(Keys(watch.Observe(Marker + "\n" + Succeeded))).IsNull();
    }

    [Test]
    public async Task A_subscription_write_that_fails_after_the_sign_in_ended_is_not_retried() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker + "\n" + Picker);
        var digit = watch.Confirm()!;
        watch.Claim(digit);
        watch.Observe("> ");
        watch.Observe(Marker + "\n" + Picker);
        watch.Refused(digit);

        await Assert.That(watch.Accepts(digit)).IsFalse();
    }

    [Test]
    public async Task A_screen_without_the_prompt_keeps_the_requested_sign_in_armed_for_the_success_screen() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Confirm();
        watch.Claim(watch.Observe(Marker + "\n" + Picker)!);
        watch.Observe("Browser didn't open? Use the url below to sign in\n\nPaste code here if prompted >", atPrompt: false);

        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(Keys(watch.Observe(Succeeded))).IsEqualTo("\r");
    }

    [Test]
    public async Task A_subscription_key_that_lands_on_a_retry_is_not_sent_again() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Claim(digit);
        watch.Refused(digit);
        watch.Claim(digit);

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsNull();
    }

    [Test]
    public async Task A_subscription_key_dropped_unwritten_is_offered_when_the_picker_returns() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Observe(Marker);

        await Assert.That(Keys(watch.Observe(Marker + "\n" + Picker))).IsEqualTo("1");
    }

    [Test]
    public async Task Two_senders_of_one_key_write_it_once() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));

        await Assert.That(watch.Claim(digit)).IsTrue();
        await Assert.That(watch.Claim(digit)).IsFalse();
    }

    [Test]
    public async Task A_failed_write_after_a_redraw_handed_the_key_out_again_still_writes_once() {
        var watch = new ClaudeSignInWatch();
        var digit = Encoding.UTF8.GetBytes("1");

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Marker + "\n" + Picker));
        watch.Claim(digit);
        watch.Refused(digit);
        Keys(watch.Observe(Marker + "\n" + Picker));

        await Assert.That(watch.Claim(digit)).IsTrue();
        await Assert.That(watch.Claim(digit)).IsFalse();
    }

    [Test]
    public async Task An_enter_dropped_unwritten_is_offered_when_the_success_screen_returns() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Confirm();
        Keys(watch.Observe(Succeeded));
        watch.Observe(Marker);

        await Assert.That(watch.SignedOut).IsTrue();
        await Assert.That(Keys(watch.Observe(Succeeded))).IsEqualTo("\r");
    }

    [Test]
    public async Task A_numbered_subscription_line_above_the_picker_is_not_chosen() {
        var watch = new ClaudeSignInWatch();

        watch.Observe(Marker);
        watch.Confirm();
        const string Reply = "Your options:\n1. Cancel the trial\n2. Your Claude subscription plan\n\n";

        await Assert.That(Keys(watch.Observe(Reply + Marker + "\n" + Picker))).IsEqualTo("1");
    }

    [Test]
    public async Task Confirming_without_a_lapse_types_nothing() {
        var watch = new ClaudeSignInWatch();

        await Assert.That(Keys(watch.Confirm())).IsNull();
        await Assert.That(watch.SignedOut).IsFalse();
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
