using Capacitor.Cli.Core.Harness.Claude;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Claude;

public class ClaudeDesktopTaskListTests {
    const string Update = "mcp__ccd_turn__update_plan";
    const string WrapUp = "mcp__ccd_turn__wrap_up";
    const string Three  = """{"items":[{"content":"a","status":"in_progress"},{"content":"b","status":"pending"},{"content":"c","status":"pending"}]}""";

    static IReadOnlyList<ClaudeDesktopTask> Fold(params (string Tool, string Input)[] calls) =>
        calls.Aggregate((IReadOnlyList<ClaudeDesktopTask>) [], (tasks, call) => ClaudeDesktopTaskList.Apply(tasks, call.Tool, call.Input));

    static string States(IReadOnlyList<ClaudeDesktopTask> tasks) =>
        string.Concat(tasks.Select(t => t.State.ToString()[..1]));

    [Test]
    public async Task Items_replace_the_list() {
        var tasks = Fold((Update, Three), (Update, """{"items":[{"content":"d","status":"completed"}]}"""));

        await Assert.That(tasks).IsEquivalentTo(new[] { new ClaudeDesktopTask("d", ClaudeDesktopTaskState.Completed) });
    }

    [Test]
    public async Task Advance_completes_the_current_step_and_starts_the_next() {
        await Assert.That(States(Fold((Update, Three), (Update, """{"advance":true}""")))).IsEqualTo("CIP");
    }

    [Test]
    public async Task Done_and_start_are_one_based_positions() {
        await Assert.That(States(Fold((Update, Three), (Update, """{"done":[1,2],"start":3}""")))).IsEqualTo("CCI");
    }

    [Test]
    public async Task Positions_outside_the_list_are_ignored() {
        await Assert.That(States(Fold((Update, Three), (Update, """{"done":[9,"x"],"start":0}""")))).IsEqualTo("IPP");
    }

    [Test]
    public async Task Wrap_up_completes_the_list() {
        await Assert.That(States(Fold((Update, Three), (WrapUp, "{}")))).IsEqualTo("CCC");
    }

    [Test]
    public async Task A_wrap_up_that_waits_on_the_user_leaves_the_list_open() {
        var tasks = Fold((Update, Three), (WrapUp, """{"recap":"r","blocked":true}"""));

        await Assert.That(States(tasks)).IsEqualTo("IPP");
    }

    [Test]
    public async Task A_position_update_with_no_list_leaves_it_empty() {
        await Assert.That(Fold((Update, """{"advance":true}"""))).IsEmpty();
    }

    [Test]
    [Arguments("{\"items\":")]
    [Arguments("[]")]
    [Arguments("""{"items":"nope"}""")]
    [Arguments("")]
    public async Task Unreadable_input_changes_nothing(string input) {
        var tasks = Fold((Update, Three));

        await Assert.That(ClaudeDesktopTaskList.Apply(tasks, Update, input)).IsSameReferenceAs(tasks);
    }

    [Test]
    public async Task Only_the_two_desktop_tools_are_list_tools() {
        await Assert.That(ClaudeDesktopTaskList.IsListTool(Update)).IsTrue();
        await Assert.That(ClaudeDesktopTaskList.IsListTool(WrapUp)).IsTrue();
        await Assert.That(ClaudeDesktopTaskList.IsListTool("update_plan")).IsFalse();
        await Assert.That(ClaudeDesktopTaskList.IsListTool(null)).IsFalse();
    }
}
