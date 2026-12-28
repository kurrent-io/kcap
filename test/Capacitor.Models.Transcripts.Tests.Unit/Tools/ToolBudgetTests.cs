using System.Globalization;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tests.Unit.Tools;

public class ToolBudgetTests {
    static ToolCallInfo Replacements(int count, string path = "a.cs") {
        var edits = Enumerable.Range(0, count).Select(i => Value.ForStruct(new() { Fields = { ["old"] = Value.ForString($"old {i}"), ["new"] = Value.ForString($"new {i}") } })).ToArray();
        var call  = new ToolCallInfo { CallId = "c1", ToolName = "edit", Arguments = new() { Fields = { ["edits"] = Value.ForList(edits) } } };
        ToolRequest.Native(AcpToolKind.Edit, ToolOperations.Change(ToolTerms.Change.Edit, path)) .ApplyTo(call);
        for (var i = 0; i < count; i++) {
            call.Invocation.Inputs.Add(Reference(ToolTerms.Input.Before, i, "old"));
            call.Invocation.Inputs.Add(Reference(ToolTerms.Input.After, i, "new"));
        }

        return call;

        static ToolInputRef Reference(string role, int i, string key) {
            var input = ToolRequest.Input(role, "edits", i, key);
            input.OperationIndex = 0;
            return input;
        }
    }

    static AssistantToolCallsGenerated Fitted(params ToolCallInfo[] calls) {
        var payload = new AssistantToolCallsGenerated { ToolCalls = { calls } };
        ToolBudget.Fit(payload);
        return payload;
    }

    [Test]
    public async Task Twenty_replacements_keep_their_forty_references() {
        var payload = Fitted(Replacements(20));

        await Assert.That(payload.ToolCalls[0].Invocation.Inputs.Count).IsEqualTo(40);
        await Assert.That(payload.ToolCalls[0].Invocation.Partial).IsFalse();
        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
    }

    [Test]
    [Arguments(33)]
    [Arguments(200)]
    public async Task References_past_the_limit_go_in_whole_pairs(int replacements) {
        var payload = Fitted(Replacements(replacements));
        var inputs  = payload.ToolCalls[0].Invocation.Inputs;

        await Assert.That(inputs.Count).IsGreaterThan(0);
        await Assert.That(inputs.Count <= ToolBudget.MaxInputs && inputs.Count % 2 == 0 && inputs[^1].Role == ToolTerms.Input.After).IsTrue();
        await Assert.That(payload.ToolCalls[0].Invocation.Partial).IsTrue();
        await Assert.That(payload.ToolCalls[0].Arguments.Fields["edits"].ListValue.Values.Count).IsEqualTo(replacements);
        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
    }

    [Test]
    public async Task An_event_over_its_budget_keeps_every_call() {
        var payload = Fitted([.. Enumerable.Range(0, 12).Select(_ => Replacements(20, new('p', 900)))]);

        await Assert.That(payload.ToolCalls.Count).IsEqualTo(12);
        await Assert.That(payload.ToolCalls.Sum(ToolBudget.Added)).IsLessThanOrEqualTo(ToolBudget.MaxAddedBytes);
        await Assert.That(payload.ToolCalls.Any(c => c.Invocation.Partial)).IsTrue();
        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
    }

    [Test]
    public async Task A_path_too_long_to_show_is_left_out_not_shortened() {
        var call = Fitted(Replacements(1, new('p', ToolBudget.MaxTargetLength + 1))).ToolCalls[0];

        await Assert.That(call.Operations.Single().TargetCase).IsEqualTo(ToolOperation.TargetOneofCase.None);
        await Assert.That(call.ToolKind).IsEqualTo(AcpToolKind.Edit);
        await Assert.That(call.Invocation.Partial).IsTrue();
    }

    /// A prefix of what a command reads would pass for the whole of it.
    [Test]
    [Arguments(200, 4)]
    [Arguments(1, ToolBudget.MaxTargetLength + 1)]
    public async Task A_command_whose_files_do_not_fit_stays_the_command_it_is(int files, int length) {
        var command = "cat " + string.Join(' ', Enumerable.Range(1, files).Select(i => "f" + i.ToString(CultureInfo.InvariantCulture).PadLeft(length - 1, '0')));
        var call    = new ToolCallInfo { CallId = "c1", ToolName = "Bash", Arguments = new() { Fields = { ["command"] = Value.ForString(command) } } };
        ToolRequest.Shell(command, "command").ApplyTo(call);
        await Assert.That(call.Operations.Count).IsEqualTo(files);

        var payload = Fitted(call);

        await Assert.That(call.Operations.Count).IsEqualTo(0);
        await Assert.That((call.ToolKind, call.Invocation.Partial)).IsEqualTo((AcpToolKind.Execute, true));
        await Assert.That(call.Invocation.Inputs.Single().ArgumentPointer).IsEqualTo("/command");
        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
    }

    /// A patch that deletes one file and edits forty is still more than a delete.
    [Test]
    public async Task Files_past_the_limit_leave_a_request_that_still_fits_its_kind() {
        var call = new ToolCallInfo { CallId = "c1", ToolName = "apply_patch" };
        ToolRequest.Native(AcpToolKind.Edit, [
            .. Enumerable.Range(0, ToolBudget.MaxFileChanges).Select(i => ToolOperations.Change(ToolTerms.Change.Delete, $"{i}.cs")), ToolOperations.Change(ToolTerms.Change.Edit, "last.cs"),
        ]).ApplyTo(call);
        var payload = Fitted(call);

        await Assert.That(payload.ToolCalls[0].Operations.Count).IsEqualTo(ToolBudget.MaxFileChanges);
        await Assert.That(payload.ToolCalls[0].ToolKind).IsEqualTo(AcpToolKind.Edit);
        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
    }

    /// A server refuses an event over the budget, and with it every event behind it.
    [Test]
    [Arguments(9_000, 1)]
    [Arguments(900, 20)]
    public async Task An_address_that_does_not_fit_is_left_out_of_the_call(int length, int calls) {
        static ToolCallInfo Read(string uri) {
            var call = new ToolCallInfo { CallId = "c1", ToolName = "ReadMcpResourceTool", Arguments = new() { Fields = { ["uri"] = Value.ForString(uri) } } };
            (ToolRequest.McpCall(McpEndpoints.Resource("docs", uri)) with { Kind = AcpToolKind.Read }).ApplyTo(call);
            return call;
        }

        var uri     = "docs://" + new string('a', length);
        var payload = Fitted([.. Enumerable.Range(0, calls).Select(_ => Read(uri))]);

        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
        await Assert.That(payload.ToolCalls.Where(c => c.Invocation.Mcp is null)).IsNotEmpty().And.All(c => c.Invocation is { Partial: true, Via: ToolTerms.Via.Mcp });
        await Assert.That(payload.ToolCalls.Select(c => c.Arguments.Fields["uri"].StringValue).Distinct()).IsEquivalentTo([uri]);
        await Assert.That(payload.ToolCalls.Count(c => c.Invocation.Mcp is not null)).IsEqualTo(calls == 1 ? 0 : 7);
    }

    /// A harness can put any word the model wrote where a language belongs.
    [Test]
    public async Task A_word_that_does_not_fit_takes_the_rest_of_the_invocation_with_it() {
        var call = new ToolCallInfo { CallId = "c1", ToolName = "ctx_execute", ToolKind = AcpToolKind.Execute, Invocation = new() { Via = ToolTerms.Via.Code, Language = new('x', 9_000) } };
        var payload = Fitted(call);

        await Assert.That(ToolFactCheck.Fault(payload, Guid.NewGuid())).IsNull();
        await Assert.That(payload.ToolCalls[0].Invocation).IsEqualTo(new() { Partial = true });
    }

    [Test]
    public async Task A_folder_too_long_to_show_leaves_the_call_marked() {
        var call = new ToolCallInfo { CallId = "c1", ToolName = "Bash", Arguments = new() { Fields = { ["command"] = Value.ForString("make") } } };
        ToolRequest.Shell("make", "command", new('d', ToolBudget.MaxTargetLength + 1)).ApplyTo(call);

        var invocation = Fitted(call).ToolCalls[0].Invocation;

        await Assert.That((invocation.HasWorkingDirectory, invocation.Partial)).IsEqualTo((false, true));
    }

    /// The mark that a list was cut is part of what it adds.
    [Test]
    public async Task Changes_that_were_cut_fit_with_their_mark() {
        for (var length = 900; length < 1_020; length++) {
            var details = new ToolResultDetails { AppliedChanges = new() { Items = { Enumerable.Range(0, 16).Select(_ => ToolOperations.FileChange(ToolTerms.Change.Edit, new('p', length))) } } };
            ToolBudget.Fit(details);

            await Assert.That((details.Partial, ToolBudget.Added(details) <= ToolBudget.MaxAddedBytes)).IsEqualTo((true, true)).Because($"{length}");
        }
    }

    [Test]
    public async Task An_endpoint_that_does_not_fit_is_left_out_of_the_result() {
        var details = new ToolResultDetails { ExitCode = 2, Mcp = McpEndpoints.Reported("docs", new('t', 9_000)) };
        ToolBudget.Fit(details);

        await Assert.That(details).IsEqualTo(new() { ExitCode = 2, Partial = true });
    }

    [Test]
    public async Task A_long_list_of_changes_is_cut_before_the_endpoint_goes() {
        var endpoint = McpEndpoints.Reported("docs", "edit");
        var details  = new ToolResultDetails { Mcp = endpoint, AppliedChanges = new() { Items = { Enumerable.Range(0, 16).Select(_ => ToolOperations.FileChange(ToolTerms.Change.Edit, new('p', 900))) } } };
        ToolBudget.Fit(details);

        await Assert.That(details.Mcp).IsEqualTo(endpoint);
        await Assert.That(details.AppliedChanges.Items).IsNotEmpty();
        await Assert.That(ToolBudget.Added(details)).IsLessThanOrEqualTo(ToolBudget.MaxAddedBytes);
    }

    [Test]
    public async Task Changes_that_do_not_fit_never_become_a_claim_that_nothing_changed() {
        var details = new ToolResultDetails { AppliedChanges = new() { Items = { ToolOperations.FileChange(ToolTerms.Change.Edit, new('p', ToolBudget.MaxTargetLength + 1)) } } };
        ToolBudget.Fit(details);

        await Assert.That(details.AppliedChanges).IsNull();
        await Assert.That(details.Partial).IsTrue();

        var none = new ToolResultDetails { AppliedChanges = new() };
        ToolBudget.Fit(none);
        await Assert.That(none.AppliedChanges).IsNotNull();
        await Assert.That(none.HasPartial).IsFalse();
    }
}
