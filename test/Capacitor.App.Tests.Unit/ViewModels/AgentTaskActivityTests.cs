using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class AgentTaskActivityTests {
    const string Update = "mcp__ccd_turn__update_plan";
    const string Three  = """{"items":[{"content":"a","status":"in_progress"},{"content":"b","status":"pending"},{"content":"c","status":"pending"}]}""";

    static AcpEventEnvelope Call(string callId, string input) => new(Kind: AcpEventKind.ToolCall, ToolCallId: callId, ToolName: Update, ToolInputJson: input);

    static AcpEventEnvelope Result(string callId, bool isError = false) => new(Kind: AcpEventKind.ToolResult, ToolCallId: callId, ToolIsError: isError);

    static ChatProjectionResult Line(params AcpEventEnvelope[] envelopes) => new(envelopes, [], []);

    static string States(AgentTaskActivity activity) => string.Concat(activity.Items.Select(t => t.State.ToString()[..1]));

    [Test]
    public async Task A_call_counts_once_its_result_arrives() {
        var activity = new AgentTaskActivity();

        await Assert.That(activity.Apply([Line(Call("c1", Three))])).IsFalse();
        await Assert.That(activity.Items).IsEmpty();
        await Assert.That(activity.Apply([Line(Result("c1"))])).IsTrue();
        await Assert.That(States(activity)).IsEqualTo("IPP");
    }

    [Test]
    public async Task A_failed_call_changes_nothing() {
        var activity = new AgentTaskActivity();
        activity.Apply([Line(Call("c1", Three), Result("c1"))]);

        await Assert.That(activity.Apply([Line(Call("c2", """{"advance":true}"""), Result("c2", isError: true))])).IsFalse();
        await Assert.That(States(activity)).IsEqualTo("IPP");
    }

    [Test]
    public async Task Older_history_is_applied_before_what_is_already_there() {
        var activity = new AgentTaskActivity();
        activity.Apply([Line(Call("c2", """{"advance":true}"""), Result("c2"))]);
        await Assert.That(activity.Items).IsEmpty();

        await Assert.That(activity.Prepend([Line(Call("c1", Three), Result("c1"))])).IsTrue();

        await Assert.That(States(activity)).IsEqualTo("CIP");
    }

    [Test]
    public async Task Clear_drops_the_list_and_calls_still_waiting() {
        var activity = new AgentTaskActivity();
        activity.Apply([Line(Call("c1", Three), Result("c1")), Line(Call("c2", """{"advance":true}"""))]);

        activity.Clear();

        await Assert.That(activity.Items).IsEmpty();
        await Assert.That(activity.Apply([Line(Result("c2"))])).IsFalse();
    }
}
