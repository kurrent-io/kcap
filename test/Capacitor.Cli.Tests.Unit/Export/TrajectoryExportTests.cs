using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Export;

namespace Capacitor.Cli.Tests.Unit.Export;

public class TrajectoryExportTests {
    [Test]
    public async Task Child_stream_is_embedded_once_with_unique_identity() {
        var api = new FakeApi();
        var result = await new TrajectoryExport(api).ReadAsync("session");
        var children = (JsonArray)result["subagent_trajectories"]!;
        await Assert.That(children.Count).IsEqualTo(1);
        await Assert.That(children[0]!["trajectory_id"]!.GetValue<string>()).IsEqualTo("session:child");
        await Assert.That(children[0]!["steps"]![0]!["step_id"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(api.Reads).IsEqualTo(2);
    }

    sealed class FakeApi : ITrajectoryApi {
        public int Reads { get; private set; }
        public Task<JsonObject> GetSessionAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(new JsonObject { ["session_id"] = sessionId, ["vendor"] = "claude" });
        public Task<JsonArray> GetEventsAsync(string sessionId, string? agentId = null, CancellationToken ct = default) {
            Reads++;
            return Task.FromResult((JsonArray)JsonNode.Parse(agentId is null ? """
                [{"event_type":"UserMessageReceived","payload":{"content":"Task"}},
                 {"event_type":"SubagentStarted","payload":{"agent_id":"child"}},
                 {"event_type":"SubagentCompleted","payload":{"agent_id":"child"}}]
                """ : """[{"event_type":"AssistantTextGenerated","payload":{"content":"Child answer"}}]""")!);
        }
    }
}
