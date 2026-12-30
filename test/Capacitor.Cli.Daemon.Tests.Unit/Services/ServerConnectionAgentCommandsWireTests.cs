using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>Pins the ReportAgentCommands payload's field names, which the server binds by name.</summary>
public class ServerConnectionAgentCommandsWireTests {
    [Test]
    public async Task The_command_list_serializes_with_the_names_the_server_binds() {
        var options = new JsonSerializerOptions();
        ServerConnection.ConfigureHubPayload(options);
        var args = new ReportAgentCommandsArgs("a1", [new("plan", "Make a plan", "<goal>", BuiltIn: true), new("ship", null, null)]);

        var json = JsonSerializer.Serialize(args, options);

        await Assert.That(json).IsEqualTo(
            """{"agent_id":"a1","commands":[{"name":"plan","description":"Make a plan","argument_hint":"\u003Cgoal\u003E","built_in":true},{"name":"ship","description":null,"argument_hint":null}]}""");
    }

    /// <summary>The shipped daemon has no reflection to fall back to, as a test run does: with it, a payload type
    /// missing from the context would pass every test here and never be sent by a release.</summary>
    [Test]
    public async Task A_payload_the_daemons_json_context_does_not_know_is_refused_here_too() {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        ServerConnection.ConfigureHubPayload(options);

        await Assert.That(() => JsonSerializer.Serialize(new Unregistered("x"), options)).Throws<NotSupportedException>();
    }

    sealed record Unregistered(string Value);
}
