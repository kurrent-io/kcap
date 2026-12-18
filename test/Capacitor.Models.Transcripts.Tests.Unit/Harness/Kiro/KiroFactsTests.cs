using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Kiro;

public class KiroFactsTests {
    static string Kas(string id, int second, string payload) =>
        $$"""{"id":"{{id}}","timestamp":"2026-12-15T12:00:{{second:00}}.000Z","sessionId":"s","payload":{{payload}}}""";

    static string Call(string id, int second, string status, string path = "a.cs") => Kas(id, second,
        $$$"""{"type":"tool_call","toolCallId":"c1","toolName":"read_file","args":{"path":"{{{path}}}"},"status":"{{{status}}}"}""");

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

    /// The call's own status word says it was run, not how it went.
    [Test]
    public async Task A_result_with_no_status_has_no_outcome() =>
        await Assert.That(FactSource.Read("kiro", Call("a", 1, "completed"), Result("")).Uses.Single().Result!.Outcome).IsEqualTo(ToolTerms.Outcome.Unknown);
}
