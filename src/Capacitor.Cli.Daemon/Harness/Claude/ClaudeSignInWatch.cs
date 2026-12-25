using System.Text;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// Follows a lapsed Claude sign-in on the live screen. Claude prints "Please run /login" once its sign-in lapses.
/// Nothing is typed until the user asks for the sign-in (<see cref="Confirm"/>). From that choice the watch types
/// /login, picks the subscription method and acknowledges the success screen, and it never types a key for a
/// screen that no longer asks for one.
///
/// The read loop observes the screen. The input lane takes a key through <see cref="Claim"/> right before it writes
/// it, and reports a claimed write that failed through <see cref="Refused"/>.
internal sealed class ClaudeSignInWatch {
    const string Marker       = "Please run /login";
    const string Subscription = "subscription";
    const string Succeeded    = "Login successful";
    const string Continue     = "Press Enter";

    static readonly byte[] LoginKeys = "/login\r"u8.ToArray();
    static readonly byte[] EnterKey  = "\r"u8.ToArray();

    readonly Lock _gate = new();
    State _state = State.Idle;
    // What the latest screen shows: the key it calls for, or null for none.
    byte[]? _flowKey;
    bool    _markerShown;
    // /login goes only to Claude's prompt box, never to a dialog drawn beside the marker.
    bool    _atPrompt;
    bool    _pickerAnswered;
    bool    _consented;
    // A repeated request whose first reply was lost must not type /login into the picker it opened.
    bool    _loginWritten;
    // The login screens drew for the requested sign-in, so a return to the prompt means that attempt was abandoned.
    bool    _loginOpened;
    // The key handed out and not yet written; the lane checks it before it writes.
    byte[]? _pending;

    // Settled is only ever entered on the success screen, and leaving that screen disarms the watch.
    enum State { Idle, SignedOut, Settled }

    bool OnSuccessScreen => Same(_flowKey, EnterKey);

    /// True while Claude says the sign-in lapsed and the success screen has not yet gone, so the agent is not
    /// yet back at its prompt.
    public bool SignedOut {
        get {
            lock (_gate) return _state != State.Idle;
        }
    }

    /// The keys to write for this screen, or null. A screen the user has not asked about gets nothing.
    /// <paramref name="midRedraw"/> marks a snapshot taken while Claude is still drawing: one with no sign-in text
    /// leaves what the last complete screen showed in place. <paramref name="atPrompt"/> says Claude's prompt box is
    /// drawn: once the user has asked for the sign-in, only that ends it, since the sign-in screens replace the box and
    /// a snapshot between two of them may show none of their text.
    public byte[]? Observe(string screen, bool midRedraw = false, bool atPrompt = true) {
        lock (_gate) {
            var marker = screen.Contains(Marker, StringComparison.Ordinal);
            // Every chunk of every Claude agent lands here, so an idle watch reads no further than the marker.
            if (_state == State.Idle && !marker) return null;
            var key = FlowOf(screen);
            if (midRedraw && !marker && key is null) return null;
            // Only the login depends on the marker and the prompt; a picker or success key stays queued while its screen is up.
            if (!Same(key, _flowKey) || !(marker && atPrompt) && Same(_pending, LoginKeys)) Drop();
            (_flowKey, _markerShown, _atPrompt) = (key, marker, atPrompt);

            // The marker that arms the watch can arrive on the same screen as the picker, so this falls through.
            if (_state == State.Idle) _state = State.SignedOut;

            if (_loginWritten && key is not null) _loginOpened = true;
            // The user left the login screens, so a login they open by hand later is theirs to answer.
            else if (_loginOpened && atPrompt && key is null) (_loginWritten, _loginOpened, _pickerAnswered, _consented) = (false, false, false, false);

            if (_state == State.Settled) {
                // Acknowledged: the watch stays until Claude leaves the success screen.
                if (!OnSuccessScreen) Disarm();
                return null;
            }

            // The marker scrolls off once the sign-in screens draw, so they keep the watch armed.
            if (!marker && _flowKey is null && (atPrompt || !_consented)) {
                Disarm();
                return null;
            }
            return Take(login: false);
        }
    }

    /// The user chose to sign in from the chat. Returns the keys to type now, or null when the screen wants none.
    public byte[]? Confirm() {
        lock (_gate) {
            if (_state == State.Idle) return null;
            _consented = true;
            if (_flowKey is not null) _loginOpened = true;
            return Take(login: true);
        }
    }

    /// True when <paramref name="keys"/> are the key handed out and not yet written. A key chosen from a screen
    /// that has since moved on is dropped rather than typed into the next prompt.
    public bool Accepts(byte[] keys) {
        lock (_gate) return Same(_pending, keys);
    }

    /// Takes the pending key for a write about to happen, so a second sender of the same key finds nothing to write.
    /// Called under the input lane, right before the write; false when the key is no longer pending.
    public bool Claim(byte[] keys) {
        lock (_gate) {
            if (!Same(_pending, keys)) return false;
            _pending = null;
            // A retry that lands after a refusal answers its screen as the first attempt would have.
            if (Same(keys, LoginKeys)) _loginWritten = true;
            else if (!Same(keys, EnterKey)) _pickerAnswered = true;
            else if (OnSuccessScreen && _state == State.SignedOut) _state = State.Settled;
            return true;
        }
    }

    /// The write of a claimed key failed. The key is pending again while its screen still asks for it, so the caller
    /// can try again, and the flags that marked it as answered are undone.
    public void Refused(byte[] keys) {
        lock (_gate) {
            if (Same(keys, LoginKeys)) {
                _loginWritten = false;
                if (_consented && _markerShown && _atPrompt && _flowKey is null) _pending = keys;
                return;
            }
            if (Same(keys, EnterKey)) {
                if (_state == State.Settled) _state = State.SignedOut;
            } else {
                _pickerAnswered = false;
            }
            if (_consented && Same(keys, _flowKey)) _pending = keys;
        }
    }

    /// The key the screen calls for, once the user has consented. Marks the key as handed out.
    byte[]? Take(bool login) {
        var wanted = Wanted();
        if (wanted is null) return null;
        if (Same(wanted, LoginKeys)) {
            // The login is typed only when asked for, never by an observed screen.
            if (!login) return null;
        } else if (OnSuccessScreen) {
            _state = State.Settled;
        } else {
            _pickerAnswered = true;
        }
        _pending = wanted;
        return wanted;
    }

    /// What the current screen calls for, given the user's consent. Keys already handed out still count here.
    byte[]? Wanted() {
        if (!_consented || _state == State.Idle) return null;
        if (_flowKey is null) return _markerShown && _atPrompt && !_loginWritten ? LoginKeys : null;
        if (OnSuccessScreen) return _state == State.Settled ? null : EnterKey;
        return _pickerAnswered ? null : _flowKey;
    }

    /// Drops the key handed out and not yet written. Its screen counts as unanswered, so that screen's next draw
    /// offers the key again.
    void Drop() {
        if (_pending is { } pending && !Same(pending, LoginKeys)) {
            if (!Same(pending, EnterKey)) _pickerAnswered = false;
            else if (_state == State.Settled) _state = State.SignedOut;
        }
        _pending = null;
    }

    void Disarm() {
        _state = State.Idle;
        _pickerAnswered = false;
        _consented = false;
        _loginWritten = false;
        _loginOpened = false;
        _pending = null;
    }

    static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    static byte[]? FlowOf(string screen) =>
        screen.Contains(Succeeded, StringComparison.Ordinal) && screen.Contains(Continue, StringComparison.Ordinal)
            ? EnterKey
            : SubscriptionChoice(screen);

    /// The number of the picker row that names a subscription, whatever its exact wording.
    /// Matching the row's text to the letter would break on the next wording change. Only the lowest block of numbered
    /// rows is the picker: a numbered list in a reply above it is not.
    static byte[]? SubscriptionChoice(string screen) {
        var rows = screen.Split('\n');
        var inPicker = false;
        for (var i = rows.Length - 1; i >= 0; i--) {
            var number = ClaudeTerminalDialogDetector.OptionNumber(rows[i]);
            if (number is null) {
                if (inPicker && string.IsNullOrWhiteSpace(rows[i])) break;
                continue;
            }
            inPicker = true;
            if (rows[i].Contains(Subscription, StringComparison.OrdinalIgnoreCase)) return Encoding.ASCII.GetBytes(number);
        }
        return null;
    }
}
