using System.Text.Json;

namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>The hub client serializes its argument through the AOT context, in the shape the server's record of the same
/// name reads.</summary>
public class PermissionAnsweredAtTerminalRequestWireTests {
    [Test]
    public async Task A_terminal_answer_is_sent_in_snake_case() {
        var json = JsonSerializer.Serialize(new PermissionAnsweredAtTerminalRequest("s1", "srv-1", "allow"),
            CapacitorJsonContext.Default.PermissionAnsweredAtTerminalRequest);

        await Assert.That(json).IsEqualTo("""{"session_id":"s1","request_id":"srv-1","behavior":"allow"}""");
    }
}
