using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

public partial class ChatTabViewModelTests {
    const string TaskCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tl","name":"mcp__ccd_turn__update_plan","input":{"items":[{"content":"a","status":"in_progress"},{"content":"b","status":"pending"}]}}]}}""";
    const string TaskResultLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tl","content":"Plan shown (2 steps)."}]}}""";
    const string WrapUpCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tw","name":"mcp__ccd_turn__wrap_up","input":{"recap":"done"}}]}}""";
    const string WrapUpResultLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tw","content":"Shown."}]}}""";

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Agent_tasks_follow_the_transcript_until_wrapped_up() {
        await RunOnUiAsync(async () => {
            var h = Claude();
            var path = Tmp.CreateFile("t.jsonl", [TaskCallLine, TaskResultLine]);

            await h.PushAsync(Dto(path));

            await Assert.That(h.Chat.AgentTasks.HasRows).IsTrue();
            await Assert.That(h.Chat.AgentTasks.HeaderText).IsEqualTo("Tasks 0/2 · a");

            File.AppendAllLines(path, [WrapUpCallLine, WrapUpResultLine]);
            await h.TickAsync();

            await Assert.That(h.Chat.AgentTasks.HasRows).IsFalse();
            await h.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Agent_tasks_do_not_carry_over_to_another_transcript() {
        await RunOnUiAsync(async () => {
            var h = Claude();
            await h.PushAsync(Dto(Tmp.CreateFile("t.jsonl", [TaskCallLine, TaskResultLine])));
            await Assert.That(h.Chat.AgentTasks.HasRows).IsTrue();

            await h.PushAsync(Dto(Tmp.CreateFile("u.jsonl", [UserLine])));
            await h.TickAsync();

            await Assert.That(h.Chat.AgentTasks.HasRows).IsFalse();
            await h.TeardownAsync();
        });
    }

    static SessionEventDto ListCallEvent(int i, string callId, string input) => RemoteFixtures.Event(i, CanonicalEventTypes.AssistantToolCallsGenerated,
        $$"""{"tool_calls":[{"call_id":"{{callId}}","tool_name":"mcp__ccd_turn__update_plan","arguments":{{input}}}]}""");

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Agent_tasks_appear_once_an_older_page_brings_the_list_an_update_moves() => RunOnUiAsync(async () => {
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var time = new FakeTimeProvider();
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 400).Select(i => i switch {
            10  => ListCallEvent(i, "l1", """{"items":[{"content":"a","status":"in_progress"},{"content":"b","status":"pending"}]}"""),
            11  => ResultEvent(i, "l1"),
            390 => ListCallEvent(i, "l2", """{"advance":true}"""),
            391 => ResultEvent(i, "l2"),
            _   => TextEvent(i),
        })]);
        RemoteTranscriptFeed? feed = null;
        var chat = RemoteChat(server, f => feed = f, time, access, readsAhead: false);
        try {
            await WaitUntilAsync(() => chat.Items.Count > 0, what: "the seed");
            await Assert.That(chat.AgentTasks.HasRows).IsFalse();

            await Assert.That(chat.RequestOlder()).IsTrue();
            await feed!.PendingOlderForTesting!;
            await WaitUntilAsync(() => chat.AgentTasks.HasRows, what: "the list from the older page");

            await Assert.That(chat.AgentTasks.HeaderText).IsEqualTo("Tasks 1/2 · b");
        } finally { await chat.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Agent_tasks_go_when_the_transcript_is_rewritten() {
        await RunOnUiAsync(async () => {
            var h = Claude();
            var path = Tmp.CreateFile("t.jsonl", [TaskCallLine, TaskResultLine]);
            await h.PushAsync(Dto(path));
            await Assert.That(h.Chat.AgentTasks.HasRows).IsTrue();

            File.WriteAllLines(path, [UserLine]);
            await h.TickAsync();

            await Assert.That(h.Chat.AgentTasks.HasRows).IsFalse();
            await h.TeardownAsync();
        });
    }
}
