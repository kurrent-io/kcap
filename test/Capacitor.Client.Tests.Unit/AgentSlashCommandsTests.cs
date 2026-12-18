using System.Text.Json;
using Capacitor.Remote.Models;

namespace Capacitor.Client.Tests.Unit;

public class AgentSlashCommandsTests {
    static AgentInstanceDto Read(string commands) => JsonSerializer.Deserialize(
        $$"""[{ "agent_id": "a1", "status": "Running", "registered_at": "2026-01-02T03:04:05Z"{{commands}} }]""",
        RemoteModelsJsonContext.Default.AgentInstanceDtoArray)![0];

    [Test]
    public async Task An_agents_commands_are_read_as_the_server_writes_them() {
        var agent = Read(""", "commands": [{ "name": "review", "description": "Review a PR", "argument_hint": "[pr]" }]""");

        await Assert.That(agent.Commands!.Items).IsEquivalentTo([new AgentSlashCommandDto { Name = "review", Description = "Review a PR", ArgumentHint = "[pr]" }]);
    }

    [Test]
    [Arguments("")]
    [Arguments(""", "commands": null""")]
    public async Task An_agent_with_no_report_has_no_list(string commands) =>
        await Assert.That(Read(commands).Commands).IsNull();

    /// <summary>A row is republished when it differs from the last fetch's, so the same commands read twice are equal.</summary>
    [Test]
    public async Task The_same_commands_read_twice_leave_the_agent_unchanged() {
        const string commands = """, "commands": [{ "name": "review" }]""";

        await Assert.That(Read(commands)).IsEqualTo(Read(commands));
        await Assert.That(Read(commands)).IsNotEqualTo(Read(""", "commands": [{ "name": "plan" }]"""));
    }
}
