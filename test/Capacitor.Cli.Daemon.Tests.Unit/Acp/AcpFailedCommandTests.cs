using System.Text.Json;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

/// <summary>Vibe reports every shell command that ran as completed, so its own record is asked how the command ended.</summary>
public class AcpFailedCommandTests {
    static readonly JsonElement EndTurn = JsonElement.Parse("""{"stopReason":"end_turn"}""");

    static JsonElement Update(JsonElement update) => FakeAcpAgent.BuildSessionUpdateNotification(FakeAcpAgent.FixedSessionId, update);

    [Test]
    [Arguments("execute", "completed", true, true)]
    [Arguments("execute", "completed", false, false)]
    [Arguments("read", "completed", true, false)]
    [Arguments("execute", "failed", false, true)]
    public async Task A_completed_command_counts_as_an_error_when_the_vendors_record_says_so(string kind, string status, bool recordSaysFailed, bool isError) {
        var asked = new List<string>();
        await using var h = new AcpRuntimeHarness(failedCommandReader: (session, call) => {
            asked.Add($"{session} {call}");

            return recordSaysFailed;
        });
        h.Fake.EnqueuePromptScript([
            Update(FakeAcpAgent.BuildToolCallUpdate("call-a", "bash", kind, "in_progress", """{"command":"false"}""")),
            Update(JsonElement.Parse($$"""{"sessionUpdate":"tool_call_update","toolCallId":"call-a","kind":"{{kind}}","status":"{{status}}","rawOutput":{"stdout":"out"} }""")),
        ], EndTurn);

        await h.StartAsync();
        var result = await h.ReadUntilAsync(e => e.Kind == AcpEventKind.ToolResult);

        await Assert.That(result.ToolIsError).IsEqualTo(isError);
        if (isError && status == "completed") await Assert.That(asked).IsEquivalentTo([$"{FakeAcpAgent.FixedSessionId} call-a"]);
    }
}
