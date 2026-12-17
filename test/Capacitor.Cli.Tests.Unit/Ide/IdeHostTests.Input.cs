using System.Text.Json.Nodes;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    static readonly Guid HeldId = Guid.Parse("3c1d6a2e-8b4f-4e0a-9a7b-5d2c1e0f9a8b");

    static JsonObject Send(string agentId, string text) => new() { ["agent_id"] = agentId, ["text"] = text };

    static JsonObject Agent(string agentId) => new() { ["agent_id"] = agentId };

    static void DaemonTakesInput(Host host) => host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, ["input/1", "compact/1"]));

    [Test]
    public async Task Sending_to_a_local_agent_has_this_machines_daemon_type_it_in() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        host.Ops.QueueSendText(new SendTextResult(true, null, null, SendTextOutcomes.Delivered));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/send", Send("a1", "Run the tests again"));

        await Assert.That(Outcome(reply)).IsEqualTo("delivered");
        await Assert.That(host.Ops.SendTextPayloads).IsEquivalentTo([("a1", "Run the tests again")]);
        await Assert.That(host.Lane.UserInputs).IsEmpty();
    }

    [Test]
    public async Task A_local_message_that_ends_the_agent_says_it_stopped() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        host.Ops.QueueSendText(new SendTextResult(true, null, null, SendTextOutcomes.Stopped));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/send", Send("a1", "/exit")))).IsEqualTo("stopped");
    }

    /// <summary>An older daemon has no send frame, so nothing is sent rather than a frame it cannot read.</summary>
    [Test]
    public async Task Sending_through_a_daemon_without_input_is_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, []));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("a1", "hi")), "unsupported");
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    [Test]
    [Arguments(SendTextReasons.Transport, "unconfirmed")]
    [Arguments(SendTextReasons.ProtectedKind, "protected")]
    [Arguments(SendTextReasons.QueueFull, "queue_full")]
    [Arguments(SendTextReasons.NoSuchAgent, "not_running")]
    [Arguments(SendTextReasons.DeliveryFailed, "failed")]
    public async Task A_daemon_refusal_of_a_send_says_why(string reason, string code) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        host.Ops.QueueSendText(new SendTextResult(false, reason, "the daemon's words", null));
        await host.InitializeAsync();

        var refusal = await ControlRefusedAsync(await host.CallAsync("agents/send", Send("a1", "hi")), code);

        await Assert.That(refusal["reason"]!.GetValue<string>()).IsEqualTo("the daemon's words");
    }

    [Test]
    public async Task A_remote_message_held_for_the_owners_approval_is_named() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.Receipt = _ => new SendUserInputReceiptDto { Outcome = "held", DispatchId = HeldId };
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/send", Send("r1", "please"));

        await Assert.That(Outcome(reply)).IsEqualTo("held");
        await Assert.That(reply["result"]!["dispatch_id"]!.GetValue<Guid>()).IsEqualTo(HeldId);
        await Assert.That(host.Lane.UserInputs).IsEquivalentTo([("r1", "please")]);
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_remote_message_the_server_accepted_is_named() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.Receipt = _ => new SendUserInputReceiptDto { Outcome = "accepted", DispatchId = HeldId };
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/send", Send("r1", "go"));

        await Assert.That(Outcome(reply)).IsEqualTo("accepted");
        await Assert.That(reply["result"]!["dispatch_id"]?.GetValue<Guid>()).IsEqualTo(HeldId);
    }

    /// <summary>A server without the receipted method sends the same way and does not say whether it held the text.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_remote_message_the_server_took_is_accepted(bool receipted) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.Receipt = _ => receipted ? new SendUserInputReceiptDto { Outcome = "accepted" } : null;
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/send", Send("r1", "go"));

        await Assert.That(Outcome(reply)).IsEqualTo("accepted");
        await Assert.That(reply["result"]!["dispatch_id"]).IsNull();
    }

    /// <summary>A word kcap does not know goes out as the server gave it rather than as one it does.</summary>
    [Test]
    public async Task A_receipt_word_kcap_does_not_know_is_passed_on() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.Receipt = _ => new SendUserInputReceiptDto { Outcome = "queued" };
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/send", Send("r1", "go")))).IsEqualTo("queued");
    }

    [Test]
    public async Task Text_the_server_dropped_is_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.Receipt = _ => new SendUserInputReceiptDto { Outcome = "dropped" };
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("r1", "hi")), "dropped");
    }

    [Test]
    public async Task A_remote_refusal_of_a_send_says_why() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([RemoteAgent("r1"), RemoteAgent("r2"), RemoteAgent("r3")]);
        host.Lane.UserInputHandler = id => Task.FromResult(id switch {
            "r1" => HubCallOutcome.Denied($"{WireTokens.QuestionPending}: a question is waiting"),
            "r2" => HubCallOutcome.Denied(WireTokens.SessionNotVisible),
            _    => HubCallOutcome.Failed("the connection dropped"),
        });
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("r1", "B")), "question_pending");
        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("r2", "B")), "denied");
        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("r3", "B")), "unconfirmed");
    }

    /// <summary>The daemon steers an attached session rather than hosting it, so its own send frame has no such agent.</summary>
    [Test]
    public async Task Sending_to_an_attached_session_goes_through_the_server() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Kind = AgentKinds.Attached });
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/send", Send("a1", "hi")))).IsEqualTo("accepted");
        await Assert.That(host.Lane.UserInputs).IsEquivalentTo([("a1", "hi")]);
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    [Test]
    [Arguments("Starting")]
    [Arguments("Resuming")]
    [Arguments("Interrupted")]
    public async Task Sending_to_an_agent_with_nothing_to_type_into_is_refused(string status) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App) with { Status = status }, RemoteAgent("r1", status)]);
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("a1", "hi")), "not_running");
        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("r1", "hi")), "not_running");
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
        await Assert.That(host.Lane.UserInputs).IsEmpty();
    }

    /// <summary>A review's terminal reads a quit as its own and ends, so the stop's force is the only way to end one.</summary>
    [Test]
    public async Task A_quit_sent_to_a_review_is_refused_as_protected() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App) with { Kind = "review" }, RemoteAgent("r1") with { LaunchKind = "Review" }]);
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("a1", " /exit ")), "protected");
        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("r1", "/QUIT")), "protected");
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
        await Assert.That(host.Lane.UserInputs).IsEmpty();
    }

    [Test]
    public async Task A_send_with_no_text_is_invalid_and_one_over_the_limit_is_too_large() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        await host.InitializeAsync();

        var empty = await host.CallAsync("agents/send", Send("a1", "  "));
        await Assert.That(empty["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("a1", new string('x', InputWire.MaxTextBytes + 1))), "too_large");
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    /// <summary>The daemon compacts a local agent through the gate the server's request passes; the server is sent its own
    /// compaction command, which it hands a daemon that compacts as a request rather than as text.</summary>
    [Test]
    public async Task Compacting_asks_this_machines_daemon_or_sends_the_server_its_command() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), RemoteAgent("r1") with { Vendor = "codex" }]);
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/compact", Agent("a1")))).IsEqualTo("compacting");
        await Assert.That(Outcome(await host.CallAsync("agents/compact", Agent("r1")))).IsEqualTo("accepted");
        await Assert.That(host.Ops.Compacted).IsEquivalentTo(["a1"]);
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
        await Assert.That(host.Lane.UserInputs).IsEquivalentTo([("r1", "/compact")]);
    }

    [Test]
    [Arguments(SendTextReasons.PromptOpen, "prompt_open")]
    [Arguments(SendTextReasons.CompactionRunning, "compaction_running")]
    [Arguments(SendTextReasons.CompactionUnsupported, "unsupported")]
    [Arguments(SendTextReasons.NotRunning, "not_running")]
    public async Task A_daemon_refusal_of_a_compaction_says_why(string reason, string code) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        host.Ops.CompactResult = _ => new SendTextResult(false, reason, "no", null);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/compact", Agent("a1")), code);
    }

    [Test]
    public async Task Compacting_through_a_daemon_that_does_not_compact_is_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, ["input/1"]));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/compact", Agent("a1")), "unsupported");
        await Assert.That(host.Ops.Compacted).IsEmpty();
    }

    /// <summary>A daemon that is reconnecting has not said what it takes, which is not the same as not taking it.</summary>
    [Test]
    public async Task Input_while_the_daemon_reconnects_says_it_is_unreachable() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { HasTerminal = true });
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connecting, "restarting", null));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", Send("a1", "hi")), "daemon_unreachable");
        await ControlRefusedAsync(await host.CallAsync("agents/compact", Agent("a1")), "daemon_unreachable");
        await ControlRefusedAsync(await host.CallAsync("agents/cancel_turn", Agent("a1")), "daemon_unreachable");
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Cancelling_a_local_agents_turn_presses_escape_in_its_terminal() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { HasTerminal = true });
        DaemonTakesInput(host);
        var pressed = new List<(string, byte[])>();
        host.PressKey = (id, key, _) => { pressed.Add((id, key)); return Task.FromResult<string?>(null); };
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/cancel_turn", Agent("a1")))).IsEqualTo("requested");
        await Assert.That(pressed.Select(p => (p.Item1, p.Item2.Single()))).IsEquivalentTo([("a1", (byte)0x1b)]);
        await Assert.That(host.Lane.SpecialKeys).IsEmpty();
    }

    /// <summary>The daemon's send frame carries text alone, so an agent with no terminal has nowhere to press the key.</summary>
    [Test]
    public async Task Cancelling_the_turn_of_a_local_agent_without_a_terminal_is_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { HasTerminal = false });
        var presses = 0;
        host.PressKey = (_, _, _) => { presses++; return Task.FromResult<string?>(null); };
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/cancel_turn", Agent("a1")), "unsupported");
        await Assert.That(presses).IsEqualTo(0);
    }

    [Test]
    public async Task A_terminal_another_client_holds_refuses_the_cancel() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { HasTerminal = true });
        DaemonTakesInput(host);
        host.PressKey = (_, _, _) => Task.FromResult<string?>("read_only");
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/cancel_turn", Agent("a1")), "read_only");
    }

    [Test]
    public async Task Cancelling_a_remote_agents_turn_has_the_server_press_escape() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([RemoteAgent("r1"), RemoteAgent("r2")]);
        host.Lane.SpecialKeyHandler = id => Task.FromResult(id == "r1" ? HubCallOutcome.Ok : HubCallOutcome.Denied(WireTokens.SessionNotVisible));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/cancel_turn", Agent("r1")))).IsEqualTo("requested");
        await ControlRefusedAsync(await host.CallAsync("agents/cancel_turn", Agent("r2")), "denied");
        await Assert.That(host.Lane.SpecialKeys).IsEquivalentTo([("r1", SpecialKeys.Escape), ("r2", SpecialKeys.Escape)]);
    }

    /// <summary>Only an attached session whose mod stops its turn can be interrupted through the server, and only a server row
    /// says whether it can.</summary>
    [Test]
    public async Task Cancelling_the_turn_of_an_attached_session_needs_its_mod() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([
            RemoteAgent("r1", kind: AgentKinds.Attached), RemoteAgent("r2", kind: AgentKinds.Attached) with { ModInterrupts = true },
            Row("a1", App) with { Kind = AgentKinds.Attached },
        ]);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/cancel_turn", Agent("r1")), "unsupported");
        await ControlRefusedAsync(await host.CallAsync("agents/cancel_turn", Agent("a1")), "unsupported");
        await Assert.That(Outcome(await host.CallAsync("agents/cancel_turn", Agent("r2")))).IsEqualTo("requested");
        await Assert.That(host.Lane.SpecialKeys).IsEquivalentTo([("r2", SpecialKeys.Escape)]);
    }
}
