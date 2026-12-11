using Capacitor.App.Services;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.Services;

public class WorkItemMainSessionsTests {
    /// A launched chat's session replaces its agent id and is marked off its work item, tried again while the server
    /// refuses; a chat New chat replaced meanwhile stays replaced, and its session is marked all the same.
    [Test]
    public async Task A_chats_session_replaces_its_agent_and_is_marked_off_its_work_item() {
        using var tmp = TempDir.WithPathTo("app-state.json", out var path);
        var time = new FakeTimeProvider();
        var refusals = 1;
        var marked = new List<string>();
        var chats = new WorkItemMainSessions(new AppStateStore(path), (workItemId, sessionId) => {
            marked.Add($"{workItemId} {sessionId}");
            return Task.FromResult(refusals-- <= 0);
        }, time);
        chats.Set("w1", "a1");
        chats.Set("w2", "a2");
        chats.Remove("w2");

        var first = chats.SessionKnownAsync("w1", "a1", "s1");
        time.Advance(TimeSpan.FromSeconds(2));
        await first;
        await chats.SessionKnownAsync("w2", "a2", "s2");

        await Assert.That(chats.Get("w1")).IsEqualTo("s1");
        await Assert.That(chats.Get("w2")).IsNull();
        await Assert.That(marked).IsEquivalentTo(["w1 s1", "w1 s1", "w2 s2"], CollectionOrdering.Matching);
    }
}
