using Capacitor.App.ViewModels;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class ComposerDraftsTests {
    /// Pins the key: either form of one agent's GUID finds its draft, and the other lane's agent of
    /// the same id does not.
    [Test]
    [Arguments(AgentOrigin.Local, "0b5f3c2e-8a41-4a8e-9a0e-3f1b2c4d5e6f", "half a thought")]
    [Arguments(AgentOrigin.Local, "0b5f3c2e8a414a8e9a0e3f1b2c4d5e6f", "half a thought")]
    [Arguments(AgentOrigin.Remote, "0b5f3c2e-8a41-4a8e-9a0e-3f1b2c4d5e6f", "")]
    public async Task A_draft_is_found_under_its_own_agent_only(AgentOrigin origin, string agentId, string expected) {
        var drafts = new ComposerDrafts();
        drafts.Set(AgentOrigin.Local, "0B5F3C2E-8A41-4A8E-9A0E-3F1B2C4D5E6F", "half a thought");

        await Assert.That(drafts.Get(origin, agentId)).IsEqualTo(expected);
    }

    /// Pins that a draft handed to the other lane is still the one a late delivery clears, and that
    /// the composer watching it there is told.
    [Test]
    [Arguments(false, "")]
    [Arguments(true, "edited")]
    public async Task A_moved_draft_is_cleared_by_its_delivery_where_it_now_lives(bool editedAfterMove, string expected) {
        var drafts = new ComposerDrafts();
        drafts.Set(AgentOrigin.Remote, "a1", "hello");
        var sent = drafts.Revision(AgentOrigin.Remote, "a1");
        var shown = new List<string>();
        using var watch = drafts.Watch(AgentOrigin.Local, "a1", shown.Add);

        drafts.Move(AgentOrigin.Remote, AgentOrigin.Local, "a1");
        if (editedAfterMove) drafts.Set(AgentOrigin.Local, "a1", "edited");
        drafts.ClearDelivered(sent);

        await Assert.That(drafts.Get(AgentOrigin.Remote, "a1")).IsEqualTo("");
        await Assert.That(drafts.Get(AgentOrigin.Local, "a1")).IsEqualTo(expected);
        await Assert.That(shown).IsEquivalentTo(editedAfterMove ? new[] { "hello" } : new[] { "hello", "" }, CollectionOrdering.Matching);
    }

    /// A stash is taken once, and follows its session to the other lane.
    [Test]
    public async Task A_stash_is_taken_once_wherever_its_session_moved() {
        var drafts = new ComposerDrafts();
        drafts.SetStash(AgentOrigin.Remote, "a1", "typing");
        drafts.Move(AgentOrigin.Remote, AgentOrigin.Local, "a1");

        await Assert.That(drafts.TakeStash(AgentOrigin.Remote, "a1")).IsEqualTo("");
        await Assert.That(drafts.TakeStash(AgentOrigin.Local, "a1")).IsEqualTo("typing");
        await Assert.That(drafts.TakeStash(AgentOrigin.Local, "a1")).IsEqualTo("");
    }

    /// A returned send whose words the draft happens to contain is still added; only the send the draft still is,
    /// unedited, is not repeated.
    [Test]
    [Arguments(false, "Do not delete the database.\n\ndelete the database.")]
    [Arguments(true, "delete the database.")]
    public async Task A_returned_send_is_left_out_only_when_the_draft_is_that_send(bool draftIsTheSend, string expected) {
        var drafts = new ComposerDrafts();
        var send = new QueuedChatMessage("delete the database.", 0, 0, null, []);
        drafts.Set(AgentOrigin.Local, "a1", draftIsTheSend ? "delete the database." : "Do not delete the database.");

        drafts.Return(AgentOrigin.Local, "a1", [send], draftIsTheSend ? send : null);

        await Assert.That(drafts.Get(AgentOrigin.Local, "a1")).IsEqualTo(expected);
    }

    /// Files returned to a lane no composer has taken them on yet follow the session when it moves again, after the
    /// ones already waiting there.
    [Test]
    public async Task Returned_files_follow_their_session_to_the_other_lane() {
        var drafts = new ComposerDrafts();
        var waiting = new StagedAttachment("waiting.log", "text/plain", new byte[4]);
        var moved = new StagedAttachment("moved.log", "text/plain", new byte[4]);
        drafts.Return(AgentOrigin.Remote, "a1", [new QueuedChatMessage("first", -1, 0, null, []) { Files = [waiting] }]);
        drafts.Return(AgentOrigin.Local, "a1", [new QueuedChatMessage("second", -1, 0, null, []) { Files = [moved] }]);

        drafts.Move(AgentOrigin.Local, AgentOrigin.Remote, "a1");

        await Assert.That(drafts.TakeReturned(AgentOrigin.Local, "a1")).IsNull();
        await Assert.That(drafts.TakeReturned(AgentOrigin.Remote, "a1")!.Select(f => f.FileName).ToList())
            .IsEquivalentTo(["waiting.log", "moved.log"], CollectionOrdering.Matching);
    }
}
