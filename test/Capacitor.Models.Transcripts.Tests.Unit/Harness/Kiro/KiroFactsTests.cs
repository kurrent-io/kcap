using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Kiro;

public class KiroFactsTests {
    static string Kas(string id, int second, string payload) =>
        $$"""{"id":"{{id}}","timestamp":"2026-12-15T12:00:{{second:00}}.000Z","sessionId":"s","payload":{{payload}}}""";

    static string Call(string id, int second, string status, string path = "a.cs") => Kas(id, second,
        $$"""{"type":"tool_call","toolCallId":"c1","toolName":"read_file","args":{"path":"{{path}}"},"status":"{{status}}"}""");

    static string Result(string success) => Kas("r", 9, $$"""{"type":"tool_result","toolCallId":"c1","content":"text"{{success}}}""");

    [Test]
    public async Task A_call_written_again_as_it_moves_on_is_one_call() {
        var use = FactSource.Read("kiro", Call("a", 1, "approved"), Call("b", 2, "completed"), Result(""","success":false""")).Uses.Single();

        await Assert.That(use.At.Second).IsEqualTo(1);
        await Assert.That(use.Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Failed);
    }

    [Test]
    public async Task A_call_written_again_with_other_arguments_is_refused_rather_than_revised() {
        var source = new FactSource(FactProjection.For("kiro")!);

        await Assert.That(source.Project(Call("a", 1, "approved")).Events.Count).IsEqualTo(1);
        await Assert.That(source.Project(Call("b", 2, "completed", "other.cs")).Rejected).IsNotNull();
    }

    /// Nothing of a refused line was recorded, so the next line that says the same is the first to say it.
    [Test]
    public async Task A_refused_line_does_not_hide_what_it_said_from_a_later_one() {
        static string Results(params (string CallId, string Text)[] said) {
            var blocks = said.Select(r => $$$"""{"kind":"toolResult","data":{"toolUseId":"{{{r.CallId}}}","content":[{"kind":"text","data":"{{{r.Text}}}"}],"status":"success"}}""");
            return $$$"""{"version":"v1","kind":"ToolResults","data":{"content":[{{{string.Join(",", blocks)}}}]}}""";
        }

        var source = new FactSource(FactProjection.For("kiro")!);
        await Assert.That(source.Project(Results(("c2", "two"))).Events.Count).IsEqualTo(1);

        await Assert.That(source.Project(Results(("c1", "one"), ("c2", "other"))).Rejected).IsNotNull();
        await Assert.That(source.Project(Results(("c1", "one"), ("c2", "two"))).Events.Select(e => ((Kurrent.Agent.Schema.Events.ToolResultReceived)e.Payload).Result)).IsEquivalentTo(["one"]);
        await Assert.That(source.Project(Results(("c1", "one"), ("c2", "two"))).Events).IsEmpty();
        await Assert.That(source.Project(Results(("c3", "three"), ("c3", "other"))).Rejected).IsNotNull();
        await Assert.That(source.Project(Results(("c3", "other"))).Events.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_read_of_a_file_and_a_listing_in_one_call_keeps_both_in_order() {
        const string args = """{"operations":[{"mode":"File","path":"README.md"},{"mode":"Directory","path":"src"}]}""";
        var call = FactSource.Read("kiro", Kas("a", 1, $$"""{"type":"tool_call","toolCallId":"c1","toolName":"fs_read","args":{{args}},"status":"approved"}""")).Uses.Single().Call!;

        await Assert.That(call.Operations.Select(o => o.ToolKind)).IsEquivalentTo([AcpToolKind.Read, AcpToolKind.Search], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(call.ToolKind).IsEqualTo(AcpToolKind.Execute);
        await Assert.That(call.Invocation.Partial).IsFalse();
    }

    /// The call's own status word says it was run, not how it went.
    [Test]
    public async Task A_result_with_no_status_has_no_outcome() =>
        await Assert.That(FactSource.Read("kiro", Call("a", 1, "completed"), Result("")).Uses.Single().Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Unknown);
}
