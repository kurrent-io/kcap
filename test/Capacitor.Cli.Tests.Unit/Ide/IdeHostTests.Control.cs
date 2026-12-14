using System.Text.Json.Nodes;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using DynamicData;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    static AgentRow RemoteAgent(string id, string status = "Running", string kind = "agent") => Row(id, App) with {
        Key = $"remote:{id}", Origin = AgentOrigin.Remote, Status = status, Kind = kind, MachineBadge = "other-box",
    };

    static async Task<JsonObject> ControlRefusedAsync(JsonObject reply, string code) {
        await Assert.That(reply["error"]?["code"]?.GetValue<int>()).IsEqualTo(IdeErrorCodes.ControlRefused);
        await Assert.That(reply["error"]!["data"]!["code"]!.GetValue<string>()).IsEqualTo(code);
        return reply["error"]!["data"]!.AsObject();
    }

    static string Outcome(JsonObject reply) => reply["result"]!["outcome"]!.GetValue<string>();

    [Test]
    public async Task Stopping_a_local_agent_asks_this_machines_daemon() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1" });

        await Assert.That(Outcome(reply)).IsEqualTo("stopped");
        await Assert.That(host.Ops.StopPayloads).IsEquivalentTo([("a1", false)]);
        await Assert.That(host.Lane.Stops).IsEmpty();
    }

    [Test]
    public async Task Stopping_a_remote_agent_asks_the_server_and_says_it_was_requested() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r1" });

        await Assert.That(Outcome(reply)).IsEqualTo("requested");
        await Assert.That(host.Lane.Stops).IsEquivalentTo(["r1"]);
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);
    }

    /// <summary>The same agent listed on both lanes is stopped where the stream shows it: this machine first.</summary>
    [Test]
    public async Task Stopping_an_agent_both_lanes_list_goes_to_the_lane_shown() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), RemoteAgent("a1")]);
        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1" }))).IsEqualTo("stopped");
        await Assert.That(host.Lane.Stops).IsEmpty();
    }

    [Test]
    [Arguments("review")]
    [Arguments("review-flow")]
    [Arguments("some-later-kind")]
    public async Task Stopping_a_protected_kind_needs_force(string kind) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App) with { Kind = kind }, RemoteAgent("r1", kind: kind)]);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1" }), "protected");
        await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r1" }), "protected");
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);
        await Assert.That(host.Lane.Stops).IsEmpty();

        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        var forced = await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1", ["force"] = true });

        await Assert.That(Outcome(forced)).IsEqualTo("stopped");
        await Assert.That(host.Ops.StopPayloads).IsEquivalentTo([("a1", true)]);
    }

    /// <summary>The server lists every remote agent as kind <c>agent</c> and says what it was launched as in its launch kind.</summary>
    [Test]
    [Arguments("Review")]
    [Arguments("ReviewFlow")]
    public async Task Stopping_a_remote_review_needs_force(string launchKind) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { LaunchKind = launchKind });
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r1" }), "protected");
        await Assert.That(host.Lane.Stops).IsEmpty();

        var forced = await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r1", ["force"] = true });

        await Assert.That(Outcome(forced)).IsEqualTo("requested");
        await Assert.That(host.Lane.Stops).IsEquivalentTo(["r1"]);
    }

    [Test]
    public async Task Stopping_a_remote_agent_launched_as_default_needs_no_force() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { LaunchKind = "Default" });
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r1" }))).IsEqualTo("requested");
    }

    [Test]
    public async Task Stopping_an_attached_session_needs_no_force() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Kind = AgentKinds.Attached });
        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1" }))).IsEqualTo("stopped");
    }

    [Test]
    [Arguments("Completed")]
    [Arguments("Failed")]
    [Arguments("Interrupted")]
    public async Task Stopping_an_agent_that_is_not_running_is_refused(string status) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Status = status });
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1" }), "not_running");
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Controlling_an_agent_no_lane_lists_is_refused() {
        using var host = new Host();
        await host.InitializeAsync();

        foreach (var method in new[] { "agents/stop", "agents/dismiss" })
            await ControlRefusedAsync(await host.CallAsync(method, new JsonObject { ["agent_id"] = "gone" }), "agent_not_found");
        await ControlRefusedAsync(
            await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "gone", ["title"] = "x" }), "agent_not_found");
    }

    [Test]
    public async Task A_stop_the_daemon_or_server_could_not_carry_out_says_why() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("a2", App), RemoteAgent("r1"), RemoteAgent("r2")]);
        host.Ops.QueueStop(new StopAgentResult(false, "skipped", "busy"));
        host.Ops.QueueStopFailure("daemon_unreachable");
        host.Lane.StopHandler = id => Task.FromResult(id == "r1" ? HubCallOutcome.NotConnected : HubCallOutcome.Denied("not yours"));
        await host.InitializeAsync();

        var declined = await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a1" }), "declined");
        await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "a2" }), "daemon_unreachable");
        await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r1" }), "not_connected");
        var denied = await ControlRefusedAsync(await host.CallAsync("agents/stop", new JsonObject { ["agent_id"] = "r2" }), "denied");

        await Assert.That(declined["reason"]!.GetValue<string>()).IsEqualTo("busy");
        await Assert.That(denied["reason"]!.GetValue<string>()).IsEqualTo("not yours");
    }

    [Test]
    public async Task Dismissing_a_failed_launch_drops_its_entry() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAgentsToEveryRootAsync("agents-1");
        host.Ide.FailLaunch("f1", new AgentLaunchFailure("at_capacity", "full", null), RemoteAgent("f1", status: "Starting"));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        await host.UntilAsync(m => m["method"]?.GetValue<string>() == "agents/changed", "agents/changed for the failed launch");

        var reply = await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "f1" });
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var changed = await host.UntilAsync(m => m["method"]?.GetValue<string>() == "agents/changed", "agents/changed for the dismissal");

        await Assert.That(Outcome(reply)).IsEqualTo("dismissed");
        await Assert.That(Strings(changed["params"]!["removes"])).IsEquivalentTo(["f1"]);
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);
        await Assert.That(host.Lane.Stops).IsEmpty();
    }

    [Test]
    public async Task Dismissing_an_interrupted_local_agent_has_the_daemon_discard_it() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Status = "Interrupted" });
        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "a1" }))).IsEqualTo("dismissed");
        await Assert.That(host.Ops.StopPayloads).IsEquivalentTo([("a1", false)]);
    }

    /// <summary>A local agent that finished is still in the daemon's table, where a stop runs as on a live agent.</summary>
    [Test]
    [Arguments("Failed")]
    [Arguments("Completed")]
    public async Task Dismissing_a_local_agent_that_finished_is_refused(string status) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Status = status });
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "a1" }), "ending");
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);
    }

    /// <summary>Discarding a review left interrupted gives up the run it could resume, so the client says it means it.</summary>
    [Test]
    public async Task Dismissing_an_ended_protected_kind_needs_force() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Status = "Interrupted", Kind = "review" });
        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "a1" }), "protected");
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);

        var forced = await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "a1", ["force"] = true });

        await Assert.That(Outcome(forced)).IsEqualTo("dismissed");
        await Assert.That(host.Ops.StopPayloads).IsEquivalentTo([("a1", true)]);
    }

    [Test]
    public async Task Dismissing_a_running_agent_is_refused_rather_than_stopping_it() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), RemoteAgent("r1")]);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "a1" }), "running");
        await ControlRefusedAsync(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "r1" }), "running");
        await Assert.That(host.Ops.StopCalls).IsEqualTo(0);
        await Assert.That(host.Lane.Stops).IsEmpty();
    }

    [Test]
    public async Task Dismissing_an_ended_remote_agent_is_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1", status: "Completed"));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "r1" }), "not_dismissable");
        await Assert.That(host.Lane.Stops).IsEmpty();
    }

    /// <summary>The daemon renames as its own account, so it is told which account the client is signed in as.</summary>
    [Test]
    public async Task Renaming_a_local_agent_asks_the_daemon_as_the_signed_in_account() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Ops.Rename = rename => Task.FromResult(new SessionRenameAckDto(true, null, "Shown"));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "github:5"));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "a1", ["title"] = "  New name  " });

        await Assert.That(Outcome(reply)).IsEqualTo("renamed");
        await Assert.That(reply["result"]!["title"]!.GetValue<string>()).IsEqualTo("Shown");
        await Assert.That(host.Ops.RenamePayloads).IsEquivalentTo([new SessionRenameDto("a1", "New name", "github:5")]);
    }

    [Test]
    public async Task Renaming_a_remote_agent_asks_the_server_for_its_session() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { SessionId = "sess-r1" });
        (string Agent, string Session, string Title)? asked = null;
        host.RemoteAgents.Rename = (agent, session, title) => {
            asked = (agent, session, title);
            return Task.FromResult(new SessionRenameResult(true, null, null));
        };
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "r1", ["title"] = "New name" });

        await Assert.That(reply["result"]!["title"]!.GetValue<string>()).IsEqualTo("New name");
        await Assert.That(asked).IsEqualTo(("r1", "sess-r1", "New name"));
    }

    [Test]
    public async Task A_rename_the_daemon_or_server_refused_says_why() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), RemoteAgent("r1") with { SessionId = "sess-r1" }]);
        host.Ops.Rename = _ => Task.FromResult(new SessionRenameAckDto(false, SessionRenameReasons.IdentityMismatch, null));
        host.RemoteAgents.Rename = (_, _, _) => Task.FromResult(new SessionRenameResult(false, null, SessionRenameReasons.NotOwned));
        await host.InitializeAsync();

        await ControlRefusedAsync(
            await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "a1", ["title"] = "x" }), SessionRenameReasons.IdentityMismatch);
        await ControlRefusedAsync(
            await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "r1", ["title"] = "x" }), SessionRenameReasons.NotOwned);
    }

    /// <summary>The daemon finishes a rename whatever happens to the caller's connection, so a lost reply is no refusal.</summary>
    [Test]
    public async Task A_local_rename_whose_reply_was_lost_is_unconfirmed() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Ops.Rename = _ => Task.FromResult(new SessionRenameAckDto(false, SessionRenameReasons.Transport, null));
        await host.InitializeAsync();

        await ControlRefusedAsync(
            await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "a1", ["title"] = "x" }), "unconfirmed");
    }

    /// <summary>A title service error can come after the write took effect, on either lane.</summary>
    [Test]
    public async Task A_rename_that_met_a_server_error_is_unconfirmed() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), RemoteAgent("r1") with { SessionId = "sess-r1" }]);
        host.Ops.Rename = _ => Task.FromResult(new SessionRenameAckDto(false, SessionRenameReasons.ServerError, null));
        host.RemoteAgents.Rename = (_, _, _) => Task.FromResult(new SessionRenameResult(false, null, SessionRenameReasons.ServerError));
        await host.InitializeAsync();

        await ControlRefusedAsync(
            await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "a1", ["title"] = "x" }), "unconfirmed");
        await ControlRefusedAsync(
            await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "r1", ["title"] = "x" }), "unconfirmed");
    }

    [Test]
    public async Task A_rename_with_no_title_is_an_invalid_request() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/rename", new JsonObject { ["agent_id"] = "a1", ["title"] = "   " });

        await Assert.That(reply["error"]?["code"]?.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Ops.RenamePayloads).IsEmpty();
    }

    /// <summary>A failed launch held under an id this machine's daemon also lists is not the entry shown when the daemon's row
    /// wins, so a dismissal goes to the daemon.</summary>
    [Test]
    public async Task Dismissing_a_local_agent_shown_over_a_held_failed_launch_goes_to_the_daemon() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Status = "Interrupted" });
        host.Ide.FailLaunch("a1", new AgentLaunchFailure("at_capacity", "full", null), RemoteAgent("a1", status: "Starting"));
        host.Ops.QueueStop(new StopAgentResult(true, "stopped", null));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/dismiss", new JsonObject { ["agent_id"] = "a1" }))).IsEqualTo("dismissed");
        await Assert.That(host.Ops.StopPayloads).IsEquivalentTo([("a1", false)]);
    }
}
