using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A steered session's permission hook over the steering socket: which prompts the daemon holds, what the hook
/// is told, and what the server hears when the terminal or the attachment settles one first.</summary>
[ExcludeOn(OS.Windows)] // steering isn't offered on Windows
[UnsupportedOSPlatform("windows")]
public class SteeringPermissionRouteTests {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    [TempDir] public required TempDir Tmp { get; init; }

    const string Session    = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const string ProcessKey = "4242:start";

    static readonly string Canonical = SessionIds.Canonical(Session)!;
    static readonly string AgentId   = ModAttachments.AgentIdFor(Canonical);
    static readonly string Prompt    = $$$"""{"session_id":"{{{Canonical}}}","tool_name":"Bash","tool_input":{"command":"ls"}}""";

    const string HandedBack = """{"taken":false}""";

    sealed class Rig : IAsyncDisposable {
        public CaptureServerConnection Hub { get; } = new();
        public FakeServerConnection Server { get; } = new(respond: null);
        public PermissionPromptBroker Broker { get; } = new();
        public ModAttachments Attachments { get; }
        public LocalPermissionBridge Bridge { get; }
        readonly SteeringEndpoint _endpoint;
        readonly string _socket;

        public Rig(TempDaemonStore daemons, TempDir tmp, bool? remoteApprovals) {
            Hub.AttachedRegistrationAnswer = _ => new AgentRegisteredResponse(true, RemoteApprovals: remoteApprovals);
            Attachments = new ModAttachments(
                Hub, new ModAttachmentStore(daemons.Store.SteeringAttachmentsPath("t"), NullLogger.Instance), () => true,
                TimeProvider.System, NullLogger.Instance, offered: true) {
                Ended         = agentId => Broker.WithdrawAttachment(agentId),
                InterruptHeld = agentId => Broker.Interrupt(agentId) > 0,
            };
            Bridge = new LocalPermissionBridge(Server, NullLogger<LocalPermissionBridge>.Instance, EphemeralLoopbackPortSource.Instance,
                TimeProvider.System, Broker, new PermissionDecisionLog(tmp.Path, NullLogger.Instance));
            _socket   = daemons.Store.SteeringSocketPath("t");
            _endpoint = new SteeringEndpoint(_socket, new SteeringRoutes(Attachments, Bridge).Table(), TimeProvider.System, NullLogger.Instance);
            _endpoint.TryBind(out _);
        }

        public async Task AttachAsync() {
            var reply = await Attachments.AttachAsync(Session, ProcessKey, null, CancellationToken.None, interrupts: true);
            if (reply.AgentId is null) throw new InvalidOperationException($"refused: {reply.Refused}");
        }

        /// <summary>A hook's request, left waiting on its connection.</summary>
        public async Task<Socket> SendAsync(string json, CancellationToken ct, string path = "/permission") {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socket), ct);
            var body = Encoding.UTF8.GetBytes(json);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            byte[] request = [.. Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n"), .. body];
            await stream.WriteAsync(request, ct);

            return socket;
        }

        /// <summary>The prompt once its server leg holds a server request, which is what a settlement is relayed against.</summary>
        public async Task<PermissionPendingDto> WaitHeldAsync() {
            await WaitUntil(() => Broker.PendingSnapshot() is [{ ServerRequestId: not null }], "the prompt is held with its server request");

            return Broker.PendingSnapshot().Single();
        }

        public async ValueTask DisposeAsync() {
            await _endpoint.DisposeAsync();
            await Attachments.DisposeAsync();
        }
    }

    Rig NewRig(bool? remoteApprovals = true) => new(Daemons, Tmp, remoteApprovals);

    static Task<PermissionDecision> Never(CancellationToken ct) => new TaskCompletionSource<PermissionDecision>().Task.WaitAsync(ct);

    /// <summary>A hook's stamp, in whole milliseconds rounded up: truncated, it can read as earlier than a prompt held in
    /// the same millisecond.</summary>
    static long SentNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1;

    [Test]
    public async Task A_remote_allow_answers_the_hook() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        var decided = new TaskCompletionSource<PermissionDecision>();
        rig.Server.AwaitScript = (_, ct) => decided.Task.WaitAsync(ct);
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        var held = await rig.WaitHeldAsync();
        decided.SetResult(new PermissionDecision("allow", null, null));

        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200",
            """{"taken":true,"output":{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}}"""));
        await Assert.That(held.AgentId).IsEqualTo(AgentId);
        await Assert.That(held.SessionId).IsEqualTo(Canonical);
        await Assert.That(rig.Server.Calls.Single().SessionId).IsEqualTo(Canonical);
    }

    /// <summary>Claude ends the hook when its terminal answers no, and nothing else reports that answer.</summary>
    [Test]
    public async Task A_hook_that_goes_away_is_reported_denied_at_the_terminal() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        hook.Dispose();

        await WaitUntil(() => rig.Server.TerminalAnswers.Count == 1, "the terminal's answer is reported");
        await Assert.That(rig.Server.TerminalAnswers.Single()).IsEqualTo((Canonical, "srv-1", "deny"));
        await Assert.That(rig.Broker.PendingSnapshot()).IsEmpty();
        await Assert.That(rig.Server.Responds).IsEmpty();
    }

    /// <summary>Once the attachment ends nobody can answer through kcap: the card is cancelled and the terminal keeps the
    /// prompt.</summary>
    [Test]
    public async Task A_detach_cancels_a_held_prompt_and_leaves_it_with_the_terminal() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        await rig.Attachments.DetachAsync(AgentId, ProcessKey);

        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", """{"taken":true}"""));
        await WaitUntil(() => rig.Server.Responds.Count == 1, "the card is resolved");
        await Assert.That(rig.Server.Responds[0].Decision.Behavior).IsEqualTo(ServerConnection.AbandonedInteractionOutcome);
        await Assert.That(rig.Server.TerminalAnswers).IsEmpty();
    }

    /// <summary>The call ran, so the terminal allowed it: the hook is told nothing, and the server hears the terminal's
    /// answer.</summary>
    [Test]
    public async Task A_finished_call_its_hook_reports_was_allowed_at_the_terminal() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        using var settled = await rig.SendAsync(
            $$$"""{"session_id":"{{{Canonical}}}","tool_use_id":"toolu_1","tool_name":"Bash","tool_input":{"command":"ls"},"sent_at":{{{SentNow()}}}}""",
            cts.Token, "/settled");

        await Assert.That(await AnswerOf(settled, cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", """{"taken":true}"""));
        await WaitUntil(() => rig.Server.TerminalAnswers.Count == 1, "the terminal's answer is reported");
        await Assert.That(rig.Server.TerminalAnswers.Single()).IsEqualTo((Canonical, "srv-1", "allow"));
        await Assert.That(rig.Server.Responds).IsEmpty();
    }

    /// <summary>A turn's end says nothing of how the terminal answered, so the server settles the prompt from the
    /// transcript.</summary>
    [Test]
    public async Task A_turn_end_its_hook_reports_withdraws_the_prompt_and_tells_the_server_nothing() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        using var settled = await rig.SendAsync($$"""{"session_id":"{{Canonical}}"}""", cts.Token, "/settled");

        await Assert.That(await AnswerOf(settled, cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", """{"taken":true}"""));
        await WaitUntil(() => rig.Bridge.ServerLegsInFlightForTest == 0, "the server leg finishes");
        await Assert.That(rig.Server.TerminalAnswers).IsEmpty();
        await Assert.That(rig.Server.Responds).IsEmpty();
    }

    /// <summary>A registration that no longer lets the owner answer remotely leaves a held prompt to its terminal, and
    /// its card is cancelled.</summary>
    [Test]
    public async Task A_registration_without_remote_answers_leaves_a_held_prompt_with_the_terminal() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        rig.Hub.AttachedRegistrationAnswer = _ => AgentRegisteredResponse.Accepted;
        await rig.Attachments.ReRegisterAsync();

        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", """{"taken":true}"""));
        await WaitUntil(() => rig.Server.Responds.Count == 1, "the card is resolved");
        await Assert.That(rig.Server.Responds[0].Decision.Behavior).IsEqualTo(ServerConnection.AbandonedInteractionOutcome);
    }

    /// <summary>The terminal may still allow a prompt left to it, so once remote answers are back that call's notice is
    /// its own, and an identical prompt held since keeps waiting.</summary>
    [Test]
    public async Task A_prompt_left_to_its_terminal_owns_its_calls_notice_after_remote_answers_return() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using (var left = await rig.SendAsync(Prompt, cts.Token)) {
            await rig.WaitHeldAsync();
            rig.Hub.AttachedRegistrationAnswer = _ => AgentRegisteredResponse.Accepted;
            await rig.Attachments.ReRegisterAsync();
            await Assert.That(await AnswerOf(left, cts.Token)).IsEqualTo(("200", """{"taken":true}"""));
        }

        rig.Hub.AttachedRegistrationAnswer = _ => new AgentRegisteredResponse(true, RemoteApprovals: true);
        await rig.Attachments.ReRegisterAsync();
        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        using var settled = await rig.SendAsync(
            $$$"""{"session_id":"{{{Canonical}}}","tool_use_id":"toolu_1","tool_name":"Bash","tool_input":{"command":"ls"},"sent_at":{{{SentNow()}}}}""",
            cts.Token, "/settled");

        await Assert.That(await AnswerOf(settled, cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(rig.Broker.PendingSnapshot().Count).IsEqualTo(1);
        await Assert.That(rig.Server.TerminalAnswers).IsEmpty();
    }

    const string Interrupted =
        """{"taken":true,"output":{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"deny","message":"Interrupted in kcap","interrupt":true}}}}""";

    /// <summary>With a prompt held, the hook's answer is what stops the turn, so the mod is told nothing. Nobody answered
    /// the prompt itself, so its card is cancelled.</summary>
    [Test]
    public async Task An_interrupt_ends_the_turn_through_a_held_prompt() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();

        await Assert.That(rig.Attachments.TakeKey(AgentId, "Escape")).IsTrue();

        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", Interrupted));
        await WaitUntil(() => rig.Server.Responds.Count == 1, "the card is resolved");
        await Assert.That(rig.Server.Responds[0].Decision.Behavior).IsEqualTo(ServerConnection.AbandonedInteractionOutcome);
        await Assert.That(rig.Server.TerminalAnswers).IsEmpty();
        await Assert.That(await rig.Attachments.NextAsync(AgentId, ProcessKey, idle: false, outstanding: null)).IsNull();
    }

    /// <summary>The mod aborted the turn its interrupt went out for, which leaves nothing for a prompt held in it since to
    /// wait for. A report from another process, or on another turn, leaves the prompt held.</summary>
    [Test]
    public async Task A_turn_the_mod_aborted_takes_its_held_prompts_with_it() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();
        await rig.Attachments.NextAsync(AgentId, ProcessKey, idle: false, outstanding: null, turnId: "t1");
        rig.Attachments.TakeKey(AgentId, "Escape");
        await Assert.That(await rig.Attachments.NextAsync(AgentId, ProcessKey, idle: false, outstanding: null, turnId: "t1"))
            .IsEqualTo(SteeringNextReply.Interrupting);

        using var hook = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();

        using (var another = await rig.SendAsync($$"""{"agentId":"{{AgentId}}","processKey":"9999:other","outcome":"aborted","turnId":"t1"}""", cts.Token, "/interrupted"))
            await Assert.That(await AnswerOf(another, cts.Token)).IsEqualTo(("200", "{}"));
        using (var later = await rig.SendAsync($$"""{"agentId":"{{AgentId}}","processKey":"{{ProcessKey}}","outcome":"aborted","turnId":"t2"}""", cts.Token, "/interrupted"))
            await Assert.That(await AnswerOf(later, cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(rig.Broker.PendingSnapshot().Count).IsEqualTo(1);

        using var aborted = await rig.SendAsync($$"""{"agentId":"{{AgentId}}","processKey":"{{ProcessKey}}","outcome":"aborted","turnId":"t1"}""", cts.Token, "/interrupted");

        await Assert.That(await AnswerOf(aborted, cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", Interrupted));
        await WaitUntil(() => rig.Server.Responds.Count == 1, "the card is resolved");
        await Assert.That(rig.Server.Responds[0].Decision.Behavior).IsEqualTo(ServerConnection.AbandonedInteractionOutcome);
    }

    [Test]
    [Arguments("not_attached")]
    [Arguments("server_said_nothing")]
    [Arguments("connection_lost")]
    public async Task A_prompt_nobody_may_answer_remotely_is_handed_back(string why) {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig(remoteApprovals: why == "server_said_nothing" ? null : true);
        if (why != "not_attached") await rig.AttachAsync();
        if (why == "connection_lost") rig.Hub.RaiseConnectionLost();

        using var hook = await rig.SendAsync(Prompt, cts.Token);

        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", HandedBack));
        await Assert.That(rig.Server.Calls).IsEmpty();
        await Assert.That(rig.Broker.PendingSnapshot()).IsEmpty();
    }

    /// <summary>A steered prompt is never refused for want of an answer: one the server can't take and no app shows goes
    /// back to its terminal.</summary>
    [Test]
    public async Task A_prompt_the_server_cannot_take_is_handed_back_not_denied() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.BeginScript = (_, _) => throw new InvalidOperationException("boom");
        await rig.AttachAsync();

        using var hook = await rig.SendAsync(Prompt, cts.Token);

        await Assert.That(await AnswerOf(hook, cts.Token)).IsEqualTo(("200", HandedBack));
    }

    /// <summary>The terminal may run a prompt handed back to it, so that call's notice is its own and leaves an identical
    /// prompt held after it waiting.</summary>
    [Test]
    public async Task A_handed_back_prompts_finished_call_leaves_an_identical_held_prompt_waiting() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        var begun = 0;
        rig.Server.BeginScript = (_, _) => Interlocked.Increment(ref begun) == 1 ? throw new InvalidOperationException("boom") : Task.FromResult("srv-2");
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        using (var first = await rig.SendAsync(Prompt, cts.Token))
            await Assert.That(await AnswerOf(first, cts.Token)).IsEqualTo(("200", HandedBack));
        using var second = await rig.SendAsync(Prompt, cts.Token);
        await rig.WaitHeldAsync();
        using var settled = await rig.SendAsync(
            $$$"""{"session_id":"{{{Canonical}}}","tool_use_id":"toolu_1","tool_name":"Bash","tool_input":{"command":"ls"},"sent_at":{{{SentNow()}}}}""",
            cts.Token, "/settled");

        await Assert.That(await AnswerOf(settled, cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(rig.Broker.PendingSnapshot().Count).IsEqualTo(1);
        await Assert.That(rig.Server.TerminalAnswers).IsEmpty();
    }

    /// <summary>An attachment, or the owner's leave to answer remotely, that ends between the route's check and the
    /// prompt's registration leaves the prompt nothing to withdraw it, so it goes back to the terminal without reaching
    /// the server.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_prompt_registered_after_its_attachment_or_grant_ended_is_handed_back(bool stillAttached) {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);

        var answer = await rig.Bridge.HoldSteeredAsync(AgentId, Canonical, JsonNode.Parse(Prompt)!, () => false, () => stillAttached,
                CancellationToken.None, CancellationToken.None)
            .WaitAsync(cts.Token);

        await Assert.That(answer).IsEqualTo((false, (string?)null));
        await Assert.That(rig.Server.Calls).IsEmpty();
        await Assert.That(rig.Broker.PendingSnapshot()).IsEmpty();
    }

    /// <summary>Held prompts keep their connections, so past the cap the mods' polls would find none.</summary>
    [Test]
    public async Task Past_the_cap_a_prompt_is_handed_back() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var rig = NewRig();
        rig.Server.AwaitScript = (_, ct) => Never(ct);
        await rig.AttachAsync();

        var held = new List<Socket>();

        try {
            for (var i = 0; i < SteeringRoutes.MaxHeldPrompts; i++) held.Add(await rig.SendAsync(Prompt, cts.Token));
            await WaitUntil(() => rig.Broker.PendingSnapshot().Count == SteeringRoutes.MaxHeldPrompts, "every prompt is held");

            using var extra = await rig.SendAsync(Prompt, cts.Token);

            await Assert.That(await AnswerOf(extra, cts.Token)).IsEqualTo(("200", HandedBack));
            await Assert.That(rig.Broker.PendingSnapshot().Count).IsEqualTo(SteeringRoutes.MaxHeldPrompts);
        } finally {
            foreach (var socket in held) socket.Dispose();
        }
    }

    static async Task<(string? Status, string Body)> AnswerOf(Socket socket, CancellationToken ct) {
        using var received = new MemoryStream();
        var buffer = new byte[4096];

        while (await socket.ReceiveAsync(buffer, SocketFlags.None, ct) is var n and > 0) received.Write(buffer, 0, n);

        var response = Encoding.UTF8.GetString(received.ToArray());
        var split    = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);

        return (response.Length == 0 ? null : response.Split(' ', 3)[1], split < 0 ? "" : response[(split + 4)..]);
    }

    static async Task WaitUntil(Func<bool> condition, string what) {
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (!condition()) {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");

            await Task.Delay(10);
        }
    }
}
