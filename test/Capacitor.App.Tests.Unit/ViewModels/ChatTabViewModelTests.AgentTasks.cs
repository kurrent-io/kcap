using static Capacitor.App.Tests.Unit.AvaloniaSession;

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
}
