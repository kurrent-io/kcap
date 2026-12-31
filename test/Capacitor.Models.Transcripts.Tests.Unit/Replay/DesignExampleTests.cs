using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using TUnit.Assertions.Enums;

namespace Capacitor.Models.Transcripts.Tests.Unit.Replay;

/// The histories the tool-use design publishes, read through the join.
public class DesignExampleTests {
    [Test]
    public async Task An_approved_pipeline_is_one_invocation_of_two_operations() {
        var history = RecordedEvents.DesignExample("A remote decision precedes a delayed pipeline");
        var use     = history.Uses.Single();

        await Assert.That(use.Call!.Operations.Select(o => o.ToolKind)).IsEquivalentTo(["read", "edit"], CollectionOrdering.Matching);
        await Assert.That(use.Call.ToolKind).IsEqualTo("execute");
        await Assert.That(use.Interrupts.Single().Resolved!.Outcome).IsEqualTo("allow_once");
        await Assert.That(use.Progress!.Content).IsEqualTo("Started");
        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
        await Assert.That(use.Result.Details!.ExitCode).IsEqualTo(2);
        await Assert.That(use.Result.Details.DurationMs).IsEqualTo(100u);
        await Assert.That(use.Result.Details.AppliedChanges).IsNull();
        await Assert.That(history.Charges.Single().Usage.TotalTokens).IsEqualTo(143);
        await AssertNothingLeftOver(history);
    }

    [Test]
    public async Task A_call_id_shared_by_three_sources_names_three_calls() {
        var history = RecordedEvents.DesignExample("Same call ID across independent sources");

        await Assert.That(history.Uses.Count).IsEqualTo(3);
        await Assert.That(history.Uses.Select(u => u.Key.Source.AgentId ?? "root")).IsEquivalentTo(["root", "kas-child", "shell-child"]);
        await Assert.That(history.Uses.Where(u => u.Result!.Outcome == ToolTerms.Outcome.Failed).Select(u => u.Key.Source.AgentId!)).IsEquivalentTo(["kas-child"]);
        await Assert.That(history.Uses.All(u => u.Call!.Operations.Single().FileRead.Path == "a.cs")).IsTrue();
    }

    [Test]
    public async Task An_endpoint_learned_late_belongs_to_the_slot_it_answers() {
        var history = RecordedEvents.DesignExample("Multi-call event with Pi-style edit inputs and late MCP identity");

        await Assert.That(history.Uses.Select(u => u.Key.Slot)).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
        await Assert.That(history.Uses[0].Call!.Invocation.Inputs.Count).IsEqualTo(4);
        await Assert.That(history.Uses[0].Result!.Details!.AppliedChanges.Items.Single().Path).IsEqualTo("a.cs");
        await Assert.That(history.Uses[0].Endpoint).IsNull();
        await Assert.That(history.Uses[1].Endpoint!.Endpoint.Server).IsEqualTo("issues");
    }

    [Test]
    public async Task A_running_script_stays_pending_beside_a_denied_edit() {
        var history = RecordedEvents.DesignExample("Incomplete execution and explicit denial");

        await Assert.That(history.Uses[0].State).IsEqualTo(ToolUseState.Pending);
        await Assert.That(history.Uses[0].Progress!.Content).IsEqualTo("RUNNING");
        await Assert.That(history.Uses[0].Call!.Operations.Count).IsEqualTo(0);
        await Assert.That(history.Uses[1].Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Denied);
        await Assert.That(history.Uses[1].Result!.Details!.AppliedChanges.Items.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_failed_patch_confirms_only_what_it_reported() {
        var use = RecordedEvents.DesignExample("A failed patch changed one file").Uses.Single();

        await Assert.That(use.Call!.Operations.Select(o => o.ToolKind)).IsEquivalentTo(["edit", "move"], CollectionOrdering.Matching);
        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
        await Assert.That(use.Result.Details!.AppliedChanges.Items.Select(i => i.Path)).IsEquivalentTo(["a.cs"]);
    }

    [Test]
    public async Task Skill_and_web_requests_are_three_calls_with_their_own_results() {
        var history = RecordedEvents.DesignExample("Skill and web search are independent of retrieval");

        await Assert.That(history.Uses.Select(u => u.Result!.Origin!)).IsEquivalentTo(["reported", "synthetic", "reported"], CollectionOrdering.Matching);
        await Assert.That(history.Uses[1].Result!.Body).IsEqualTo("");
        await Assert.That(history.Uses[2].Result!.Details!.OutputTruncated).IsTrue();
        await AssertNothingLeftOver(history);
    }

    [Test]
    public async Task A_mixed_command_that_reads_a_skill_stays_one_command() {
        var history = RecordedEvents.DesignExample("An injected skill is reread in a mixed shell command");

        await Assert.That(history.Uses.Single().Call!.ToolKind).IsEqualTo("execute");
        await Assert.That(history.Uses.Single().Call!.Operations.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Only_a_call_that_names_its_parent_has_one() {
        var history = RecordedEvents.DesignExample("An explicit parent and three different MCP failures");
        var calls   = history.Uses.ToDictionary(u => u.Call!.CallId);

        await Assert.That(calls.Count).IsEqualTo(4);
        await Assert.That(calls["mc1"].Parent).IsEqualTo(calls["js"].Key);
        await Assert.That(calls["mc1"].Endpoint!.GroupKey).IsEqualTo("kcap-plans");
        await Assert.That(calls["mc2"].Parent ?? calls["mc3"].Parent).IsNull();
        await Assert.That(calls["mc2"].Endpoint!.GroupKey ?? calls["mc3"].Endpoint!.GroupKey).IsNull();
        await Assert.That(calls["mc3"].Endpoint!.Endpoint.Method).IsEqualTo("tools/call");
        await Assert.That(((string[])["mc1", "mc2", "mc3"]).Select(c => calls[c].Result!.Details!.McpResult.ErrorKind)).IsEquivalentTo(["tool", "protocol", "transport"]);
        await Assert.That(calls["js"].State).IsEqualTo(ToolUseState.Pending);
    }

    [Test]
    public async Task A_watched_question_is_one_interrupt_on_its_own_slot() {
        var history = RecordedEvents.DesignExample("A watched question accompanies plan and agent requests");

        await Assert.That(history.Uses.Count).IsEqualTo(3);
        await Assert.That(history.Uses.SelectMany(u => u.Interrupts).Count()).IsEqualTo(1);
        await Assert.That(history.Uses[2].Interrupts.Single().Resolved!.Answers.Single().Text).IsEqualTo("Yes");
        await Assert.That(history.Uses[2].Result!.Body).IsEqualTo("Question submitted");
        await AssertNothingLeftOver(history);
    }

    static async Task AssertNothingLeftOver(ToolHistory history) {
        await Assert.That(history.Unresolved).IsEmpty();
        await Assert.That(history.Rejected).IsEmpty();
        await Assert.That(history.Uses.All(u => u.Gap == ToolUseGap.None)).IsTrue();
    }
}
