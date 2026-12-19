using Capacitor.Models.Transcripts.Tests.Unit.Facts;
using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.OpenCode;

public class OpenCodeFactsTests {
    static string Message(string parts, int output = 34) =>
        $$$"""{"info":{"role":"assistant","parentID":"msg_u","modelID":"m","providerID":"p","tokens":{"input":100,"output":{{{output}}},"reasoning":0,"cache":{"read":0,"write":0}},"time":{"created":1782242800000,"completed":1782242802500},"finish":"stop","id":"msg_a","sessionID":"ses"},"parts":[{{{parts}}}]}""";

    static string Tool(string status, string tail, string id = "prt_1") =>
        $$$"""{"type":"tool","tool":"bash","callID":"{{{id}}}","id":"{{{id}}}","sessionID":"ses","messageID":"msg_a","state":{"status":"{{{status}}}","input":{"command":"cat a.cs"},{{{tail}}},"time":{"start":1782242800000,"end":1782242801000} } }""";

    [Test]
    public async Task A_message_sent_again_with_more_in_it_is_charged_once() {
        var history = FactSource.Read("opencode",
            Message(Tool("completed", "\"output\":\"a\",\"metadata\":{\"exit\":0}")),
            Message(Tool("completed", "\"output\":\"a\",\"metadata\":{\"exit\":0}") + "," + Tool("completed", "\"output\":\"b\",\"metadata\":{\"exit\":1}", "prt_2")));

        await Assert.That(history.Uses.Select(u => u.Result!.Outcome!)).IsEquivalentTo([ToolTerms.Outcome.Succeeded, ToolTerms.Outcome.Failed]);
        await Assert.That(history.Charges.Single().Usage.TotalTokens).IsEqualTo(134L);
    }

    [Test]
    [Arguments("The user rejected permission to use this specific tool call.", ToolTerms.Outcome.Denied)]
    [Arguments("Tool execution aborted", ToolTerms.Outcome.Cancelled)]
    [Arguments("File not found: a.cs", ToolTerms.Outcome.Failed)]
    public async Task An_error_says_whether_it_ran(string error, string outcome) {
        var use = FactSource.Read("opencode", Message(Tool("error", $"\"error\":\"{error}\""))).Uses.Single();

        await Assert.That(use.Result!.Outcome).IsEqualTo(outcome);
        await Assert.That(use.Call!.Operations.Single().FileRead.Path).IsEqualTo("a.cs");
    }
}
