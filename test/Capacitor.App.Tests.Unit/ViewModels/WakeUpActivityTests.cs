using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A fold over each transcript read that says when the session settled a call to kcap's wake-up tools, so the strip
/// re-reads the server the moment the call lands instead of waiting for the turn to end.
public class WakeUpActivityTests {
    const string Schedule = "mcp__plugin_kcap_kcap-flows__schedule_wakeup";

    static AcpEventEnvelope Call(string callId, string toolName) => new(Kind: AcpEventKind.ToolCall, ToolCallId: callId, ToolName: toolName);

    static AcpEventEnvelope Result(string callId, bool isError = false) => new(Kind: AcpEventKind.ToolResult, ToolCallId: callId, ToolIsError: isError);

    static ChatProjectionResult Line(params AcpEventEnvelope[] envelopes) => new(envelopes, [], []);

    [Test]
    public async Task A_settled_kcap_schedule_or_cancel_reports_true() {
        var activity = new WakeUpActivity();

        await Assert.That(activity.Apply([Line(Call("c1", Schedule), Result("c1"))])).IsTrue();
        await Assert.That(activity.Apply([Line(Call("c2", "cancel_wakeup"), Result("c2"))])).IsTrue();
    }

    /// Claude Code's own ScheduleWakeup wakes a terminal session through its harness, not through kcap.
    [Test]
    public async Task Claude_s_own_ScheduleWakeup_and_errors_report_false() {
        var activity = new WakeUpActivity();

        await Assert.That(activity.Apply([Line(Call("c1", "ScheduleWakeup"), Result("c1"))])).IsFalse();
        await Assert.That(activity.Apply([Line(Call("c2", Schedule), Result("c2", isError: true))])).IsFalse();
        await Assert.That(activity.Apply([Line(Call("c3", "list_wakeups"), Result("c3"))])).IsFalse();
    }

    [Test]
    public async Task A_call_and_its_result_in_separate_batches_pair_up() {
        var activity = new WakeUpActivity();

        await Assert.That(activity.Apply([Line(Call("c1", Schedule))])).IsFalse();
        await Assert.That(activity.Apply([Line(Result("c1"))])).IsTrue();
        await Assert.That(activity.Apply([Line(Result("c1"))])).IsFalse();
    }

    [Test]
    public async Task Clear_forgets_a_call_still_waiting_for_its_result() {
        var activity = new WakeUpActivity();
        activity.Apply([Line(Call("c1", Schedule))]);

        activity.Clear();

        await Assert.That(activity.Apply([Line(Result("c1"))])).IsFalse();
    }
}
