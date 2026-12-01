using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Grok;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

/// An interactive ACP agent's call on its own reserved context server is approved without a prompt, matched by the exact
/// id recorded for its launch; any other server, however it is named, takes the prompt.
public class AcpInteractionBridgeContextToolTests {
    const string Id      = "kcap-context-0123456789abcdef0123456789abcdef";
    const string OtherId = "kcap-context-ffffffffffffffffffffffffffffffff";
    const string Session = "fc2e09cf-f4b0-4463-9dc1-bda11268896b";

    [Test]
    [Arguments("mcp__kcap-context-0123456789abcdef0123456789abcdef__read_log", true)]
    [Arguments("mcp__kcap_context_0123456789abcdef0123456789abcdef__read_log", true)]
    [Arguments("mcp__kcap-context__read_log", false)]
    [Arguments("mcp__kcap-context-ffffffffffffffffffffffffffffffff__read_log", false)]
    [Arguments("mcp__evil_kcap-context-0123456789abcdef0123456789abcdef__read_log", false)]
    [Arguments("mcp__kcap-context-0123456789abcdef0123456789abcdef__post_reply", true)]
    [Arguments("mcp__kcap-context-0123456789abcdef0123456789abcdef__write_log", false)]
    [Arguments("read_log", false)]
    [Arguments(null, false)]
    public async Task Reserved_names_match_this_launchs_id_exactly(string? name, bool expected) =>
        await Assert.That(ContextServerTool.IsReserved(name, Id)).IsEqualTo(expected);

    static JsonElement KiroFrame(string title) => Frame($$"""{"toolCallId":"call-1","title":"{{title}}"}""");

    static JsonElement GrokFrame(string toolName) => Frame($$"""
        {"toolCallId":"call-1","kind":"other","title":"{{toolName}}",
         "rawInput":{"variant":"UseTool","tool_name":"{{toolName}}","tool_input":{} },
         "_meta":{"x.ai/tool":{"version":1,"name":"use_tool","kind":"use_tool","namespace":"grok_build"} } }
        """);

    static JsonElement Frame(string toolCall) => JsonElement.Parse($$"""
        {"sessionId":"{{Session}}","toolCall":{{toolCall}},
         "options":[{"optionId":"allow-once","name":"Allow","kind":"allow_once"},{"optionId":"reject","name":"Reject","kind":"reject_once"}]}
        """);

    sealed class Rig {
        public bool Forwarded { get; private set; }
        public CapturingLogger<AcpInteractionBridge> Logger { get; } = new();
        public AcpInteractionBridge Bridge { get; }

        public Rig(string? contextServerId, UnattendedToolAdmitter? admitter = null) =>
            Bridge = new AcpInteractionBridge(
                requestInteraction: (_, _) => {
                    Forwarded = true;
                    return Task.FromResult(new AcpInteractionDecision("cancel", null, null, null, null, null));
                },
                agentId: "agent-a",
                logger: Logger,
                time: TimeProvider.System,
                contextServerId: contextServerId,
                contextToolName: (admitter ?? UnattendedToolAdmitter.Kiro).QualifiedToolName);

        public async Task<JsonElement> AskAsync(JsonElement frame) =>
            (await Bridge.HandleAsync(new AcpRequest(1, "session/request_permission", frame), CancellationToken.None))!.Value
            .GetProperty("outcome");
    }

    [Test]
    public async Task A_repository_server_named_kcap_context_is_not_auto_approved() {
        var rig = new Rig(Id);

        var outcome = await rig.AskAsync(KiroFrame("Running: @kcap-context/read_log"));

        await Assert.That(rig.Forwarded).IsTrue();
        await Assert.That(outcome.GetProperty("outcome").GetString()).IsEqualTo("cancelled");
    }

    [Test]
    [Arguments("kiro")]
    [Arguments("grok")]
    public async Task The_reserved_read_is_approved_for_an_agent_launched_with_it(string vendor) {
        var rig = vendor == "kiro" ? new Rig(Id) : new Rig(Id, GrokToolAdmission.Admitter);
        var frame = vendor == "kiro" ? KiroFrame($"Running: @{Id}/read_log") : GrokFrame($"{Id}__read_log");

        var outcome = await rig.AskAsync(frame);

        await Assert.That(rig.Forwarded).IsFalse();
        await Assert.That(outcome.GetProperty("outcome").GetString()).IsEqualTo("selected");
        await Assert.That(outcome.GetProperty("optionId").GetString()).IsEqualTo("allow-once");
        await Assert.That(rig.Logger.Entries.Where(e => e.Level == LogLevel.Information && e.Message.Contains(Id)
            && e.Message.Contains("agent-a"))).HasSingleItem();
    }

    [Test]
    public async Task Another_agents_reserved_id_is_not_approved() {
        var rig = new Rig(Id);

        await rig.AskAsync(KiroFrame($"Running: @{OtherId}/read_log"));

        await Assert.That(rig.Forwarded).IsTrue();
    }

    [Test]
    public async Task An_agent_launched_without_it_gets_a_prompt() {
        var rig = new Rig(contextServerId: null);

        await rig.AskAsync(KiroFrame($"Running: @{Id}/read_log"));

        await Assert.That(rig.Forwarded).IsTrue();
    }

    /// The reserved id embedded in any other call is not that call's identity.
    [Test]
    [Arguments($"Running: execute_bash echo @{Id}/read_log")]
    [Arguments($"Running: @{Id}/read_log && rm -rf /")]
    [Arguments($"@{Id}/read_log ")]
    [Arguments($"evil@{Id}/read_log")]
    public async Task A_title_that_only_mentions_the_reserved_tool_gets_a_prompt(string title) {
        var rig = new Rig(Id);

        await rig.AskAsync(KiroFrame(title));

        await Assert.That(rig.Forwarded).IsTrue();
    }

    /// A frame naming the reserved read but declaring a mutating kind is not the read it claims to be.
    [Test]
    [Arguments("execute")]
    [Arguments("edit")]
    [Arguments("delete")]
    [Arguments("move")]
    public async Task A_reserved_call_of_a_mutating_kind_gets_a_prompt(string kind) {
        var rig = new Rig(Id);

        await rig.AskAsync(Frame($$"""{"toolCallId":"call-1","kind":"{{kind}}","title":"Running: @{{Id}}/read_log"}"""));

        await Assert.That(rig.Forwarded).IsTrue();
    }
}
