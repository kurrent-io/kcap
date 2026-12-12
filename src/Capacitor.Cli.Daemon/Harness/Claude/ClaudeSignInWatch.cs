namespace Capacitor.Cli.Daemon.Harness.Claude;

/// Follows a lapsed Claude sign-in on the live screen. Claude prints "Please run /login" once its
/// sign-in lapses, and the chat's sign-in button types /login. From that marker the subscription
/// method is picked and the success screen is acknowledged, so the agent resumes without a terminal.
/// Keys are sent only while the marker is on screen: the marker is what arms the watch, never a timer.
internal sealed class ClaudeSignInWatch {
    const string Marker       = "Please run /login";
    const string Subscription = "subscription";
    const string Succeeded    = "Login successful";
    const string Continue     = "Press Enter";
    const char   Cursor       = '❯';

    static readonly byte[] EnterKey = "\r"u8.ToArray();

    State _state = State.Idle;
    bool  _pickerAnswered;

    enum State { Idle, SignedOut, Settled }

    /// True while Claude says the sign-in lapsed and the success screen has not yet been acknowledged.
    public bool SignedOut => _state == State.SignedOut;

    /// The keys to write for this screen, or null. A key is returned once per screen state: the
    /// subscription choice once per picker, the Enter once per success screen.
    public byte[]? Observe(string screen) {
        var marker = screen.Contains(Marker, StringComparison.Ordinal);
        if (_state == State.Idle) {
            if (!marker) return null;
            // The marker that arms the watch can arrive on the same screen as the picker, so this falls through.
            _state = State.SignedOut;
        } else if (_state == State.Settled) {
            if (!marker) Disarm();
            return null;
        }

        // The marker scrolls off once the picker and the success screen draw, so the sign-in screens keep the watch armed.
        if (!marker && !InSignInFlow(screen)) {
            Disarm();
            return null;
        }

        if (screen.Contains(Succeeded, StringComparison.Ordinal) && screen.Contains(Continue, StringComparison.Ordinal)) {
            _state = State.Settled;
            return EnterKey;
        }
        if (!_pickerAnswered && SubscriptionChoice(screen) is { } choice) {
            _pickerAnswered = true;
            return choice;
        }
        return null;
    }

    void Disarm() {
        _state = State.Idle;
        _pickerAnswered = false;
    }

    static bool InSignInFlow(string screen) =>
        screen.Contains(Succeeded, StringComparison.Ordinal) || SubscriptionChoice(screen) is not null;

    /// The digit of the numbered picker row that names a subscription, whatever its exact wording.
    /// Matching the row's text to the letter would break on the next wording change.
    static byte[]? SubscriptionChoice(string screen) {
        foreach (var raw in screen.Split('\n')) {
            var line = raw.TrimStart().TrimStart(Cursor).TrimStart();
            if (line.Length < 3 || !char.IsAsciiDigit(line[0]) || line[1] != '.') continue;
            if (!line.Contains(Subscription, StringComparison.OrdinalIgnoreCase)) continue;
            return [(byte)line[0]];
        }
        return null;
    }
}
