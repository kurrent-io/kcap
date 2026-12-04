using Capacitor.App.ViewModels;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A refused resume says why in words the user can act on; a lasting refusal is not offered again.
public class HandoffFailureTextTests {
    /// The server refuses to resume the session of an agent that left a conversation still open, until it closes.
    [Test]
    public async Task A_session_whose_agent_left_an_open_conversation_says_so() {
        const string refusal = "resume_left_group: The agent left a group chat that is still open.";

        await Assert.That(HandoffFailureText.ResumeFallback(refusal)).IsEqualTo(
            "Couldn't resume this session here (its agent left a conversation that's still open). Hand off starts a new session with its context.");
        await Assert.That(HandoffFailureText.RulesOutResume(refusal)).IsFalse();
    }
}
