using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Client.Tests.Unit;

public class AgentAttentionTests {
    static readonly RepoIdentity Repo = new("github.com/kurrent-io/kcap", "kurrent-io/kcap");

    static AgentRow Row(string status = "Running", string kind = "agent", bool? awaiting = null) =>
        AgentRow.FromLocal(new("a1", kind, "claude", "/repo", status, null, null, null, DateTime.UtcNow, null, null, AwaitingInput: awaiting), Repo);

    /// Only a running turn is Working; background subagents and commands never stand in for one.
    [Test]
    [Arguments("Running", false, true)]
    [Arguments("Running", true, false)]
    [Arguments("Running", null, false)]
    [Arguments("Starting", false, false)]
    [Arguments("Completed", false, false)]
    public async Task Only_a_running_turn_is_working(string status, bool? awaitingInput, bool working) {
        await Assert.That(AgentAttention.IsWorking(status, awaitingInput)).IsEqualTo(working);
    }

    [Test]
    [Arguments("Failed")]
    [Arguments("Interrupted")]
    public async Task A_failed_or_interrupted_agent_needs_attention(string status) {
        await Assert.That(AgentAttention.NeedsAttention(Row(status))).IsTrue();
    }

    /// A flow participant between rounds waits on the flow, not the user.
    [Test]
    [Arguments("agent", true)]
    [Arguments("review", true)]
    [Arguments("review-flow", false)]
    public async Task Only_an_agent_the_user_can_answer_waits_on_them(string kind, bool waits) {
        var row = Row(kind: kind, awaiting: true);

        await Assert.That(AgentAttention.WaitsOnUser(row)).IsEqualTo(waits);
        await Assert.That(AgentAttention.NeedsAttention(row)).IsEqualTo(waits);
    }

    [Test]
    public async Task A_usage_limit_needs_attention_only_when_it_asks() {
        var question = new UsageLimitNoticeDto(UsageLimitKinds.Blocked, "Limit reached", "Pick one", [new(1, "Wait")]);
        var notice   = new UsageLimitNoticeDto(UsageLimitKinds.Retrying, "Retrying", "", null);

        await Assert.That(AgentAttention.NeedsAttention(Row(awaiting: false) with { UsageLimit = question })).IsTrue();
        await Assert.That(AgentAttention.NeedsAttention(Row(awaiting: false) with { UsageLimit = notice })).IsFalse();
    }

    /// Each fact outranks every one below it, so a row resolves to the first that holds.
    [Test]
    public async Task The_first_kind_that_holds_wins() {
        var dialog = new TerminalDialogDto("Trust this MCP server?", "", ["Yes", "No"], 0, "");
        var row = Row(awaiting: true) with { TerminalDialog = dialog, IsStale = true };

        await Assert.That(AgentAttention.KindOf(row with { Status = "Failed" }, pending: true, answerExpected: true)).IsEqualTo(AgentStatusKind.Failed);
        await Assert.That(AgentAttention.KindOf(row with { Status = AgentRow.DaemonDownStatus }, answerExpected: true)).IsEqualTo(AgentStatusKind.DaemonDown);
        await Assert.That(AgentAttention.KindOf(row, pending: true, answerExpected: true)).IsEqualTo(AgentStatusKind.Answer);
        await Assert.That(AgentAttention.KindOf(row)).IsEqualTo(AgentStatusKind.NeedsYou);
        await Assert.That(AgentAttention.KindOf(row with { TerminalDialog = null })).IsEqualTo(AgentStatusKind.Idle);
        await Assert.That(AgentAttention.KindOf(row with { TerminalDialog = null, AwaitingInput = false })).IsEqualTo(AgentStatusKind.Working);
        await Assert.That(AgentAttention.KindOf(row with { TerminalDialog = null, AwaitingInput = null })).IsEqualTo(AgentStatusKind.Stale);
        await Assert.That(AgentAttention.KindOf(row with { TerminalDialog = null, AwaitingInput = null, IsStale = false }))
            .IsEqualTo(AgentStatusKind.Other);
    }

    [Test]
    public async Task A_terminal_dialog_needs_attention() {
        var row = Row(awaiting: false) with { TerminalDialog = new("Trust this MCP server?", "", ["Yes", "No"], 0, "") };

        await Assert.That(AgentAttention.NeedsAttention(row)).IsTrue();
        await Assert.That(AgentAttention.NeedsAttention(row with { TerminalDialog = null })).IsFalse();
    }
}
