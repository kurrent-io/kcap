using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness.Kiro;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

/// <summary>Kiro's KAS engine, in kiro-cli and in Kiro Crew alike, gives an MCP server no session: the caller is
/// read from the session logs, where KAS writes a call as pending before it reaches the server.</summary>
public class KiroToolCallerTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static readonly Guid Caller = Guid.Parse("846e2d1d-47db-4eb3-b18f-14bfe87219cd");
    static readonly Guid Other  = Guid.Parse("009b9568-71c9-49dc-b4c3-3dc4e0c084af");

    const string Tool = "declare_work_item";
    static JsonObject Args => new() { ["issue"] = "first" };

    /// <summary>A model calls a loaded tool through KAS's <c>tool_call</c>, or calls it by name.</summary>
    static string Pending(string callId, string tool, JsonNode args, bool direct, string server = "kcap-workitems") => new JsonObject {
        ["payload"] = direct
            ? new JsonObject {
                ["type"] = "tool_call", ["toolCallId"] = callId, ["toolName"] = $"mcp_{server.Replace('-', '_')}_{tool}",
                ["title"] = $"@{server}/{tool}", ["args"] = args, ["status"] = "pending",
            }
            : new JsonObject {
                ["type"] = "tool_call", ["toolCallId"] = callId, ["toolName"] = "tool_call", ["status"] = "pending",
                ["args"] = new JsonObject { ["tool_id"] = $"tool::{server}::{tool}", ["arguments"] = args },
            },
    }.ToJsonString();

    static string Answered(string callId) =>
        new JsonObject { ["payload"] = new JsonObject { ["type"] = "tool_result", ["toolCallId"] = callId, ["content"] = "ok" } }.ToJsonString();

    string Session(Guid id, params string[] lines) {
        var dir = Tmp.CreateDir($"6919d17b536feed3/sess_{id:D}");
        File.WriteAllLines(KiroKasSessions.MessagesPath(dir.Path), lines);

        return KiroKasSessions.MessagesPath(dir.Path);
    }

    Guid? Find(JsonNode args) => KiroToolCaller.Find(Tmp.Path, Tool, args, DateTime.UtcNow);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_session_with_this_call_pending_is_the_caller(bool direct) {
        Session(Caller, Pending("t1", Tool, Args, direct));
        Session(Other, Pending("t2", "list_loose_ends", Args, direct));

        await Assert.That(Find(Args)).IsEqualTo(Caller);
    }

    /// <summary>Crew pools servers across chats, so the same tool on another server is another server's call.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_same_tool_on_another_server_is_not_this_call(bool direct) {
        Session(Caller, Pending("t1", Tool, Args, direct));
        Session(Other, Pending("t2", Tool, Args, direct, server: "other-server"));

        await Assert.That(Find(Args)).IsEqualTo(Caller);
    }

    /// <summary>What a config calls the server is a label: the tool's name already tells it apart from every other of kcap's.</summary>
    [Test]
    [Arguments("kcap", true)]
    [Arguments("kcap-work", true)]
    [Arguments("kcap-judge", false)]
    [Arguments("my-kcap", false)]
    [Arguments("kcapfoo", false)]
    [Arguments("workitems", false)]
    public async Task Any_server_of_kcaps_can_be_the_one_called(string server, bool found) {
        Session(Caller, Pending("t1", Tool, Args, direct: false, server));
        await Assert.That(Find(Args)).IsEqualTo(found ? Caller : null);

        Session(Caller, Pending("t1", Tool, Args, direct: true, server));
        await Assert.That(Find(Args)).IsEqualTo(found ? Caller : null);
    }

    [Test]
    public async Task A_tool_whose_name_only_ends_the_same_is_not_this_call() {
        Session(Caller, Pending("t1", "re" + Tool, Args, direct: true));

        await Assert.That(Find(Args)).IsNull();
    }

    [Test]
    public async Task The_same_call_pending_on_two_kcap_servers_names_neither_session() {
        Session(Caller, Pending("t1", Tool, Args, direct: false, server: "kcap-workitems"));
        Session(Other, Pending("t2", Tool, Args, direct: false, server: "kcap-work"));

        await Assert.That(Find(Args)).IsNull();
    }

    [Test]
    public async Task A_call_already_answered_names_no_session() {
        Session(Caller, Pending("t1", Tool, Args, direct: false), Answered("t1"));

        await Assert.That(Find(Args)).IsNull();
    }

    [Test]
    public async Task A_pending_call_with_other_arguments_names_no_session() {
        Session(Caller, Pending("t1", Tool, new JsonObject { ["issue"] = "second" }, direct: false));

        await Assert.That(Find(Args)).IsNull();
    }

    /// <summary>Two chats making the same call at once cannot be told apart, so neither is claimed.</summary>
    [Test]
    public async Task The_same_call_pending_in_two_sessions_names_neither() {
        Session(Caller, Pending("t1", Tool, Args, direct: false));
        Session(Other, Pending("t2", Tool, Args, direct: true));

        await Assert.That(Find(Args)).IsNull();
    }

    /// <summary>KAS writes a call just before making it, so a log untouched for longer is not the caller's.</summary>
    [Test]
    public async Task A_session_idle_past_the_window_is_not_the_caller() {
        var log = Session(Caller, Pending("t1", Tool, Args, direct: false));
        File.SetLastWriteTimeUtc(log, DateTime.UtcNow - KiroToolCaller.Window - TimeSpan.FromSeconds(5));

        await Assert.That(Find(Args)).IsNull();
    }
}
