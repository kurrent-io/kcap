using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    static readonly Guid QueuedId = Guid.Parse("6f0c2b9e-1d4a-4c3b-8e5f-2a7d9c1b0e44");
    static readonly DateTimeOffset QueuedAt = new(2026, 1, 2, 4, 0, 0, TimeSpan.Zero);

    static JsonObject Decide(string agentId, Guid dispatchId, string decision) =>
        new() { ["agent_id"] = agentId, ["dispatch_id"] = dispatchId.ToString(), ["decision"] = decision };

    static JsonObject Discard(string agentId, Guid dispatchId) => new() { ["agent_id"] = agentId, ["dispatch_id"] = dispatchId.ToString() };

    /// <summary>Subscribes, and waits until the host counts the agent among those it shows, which it publishes after the
    /// snapshot.</summary>
    static async Task WatchAsync(Host host, string agentId) {
        IReadOnlySet<string> watched = new HashSet<string>();
        using var _ = host.Ide.WatchedAgents.Subscribe(set => Volatile.Write(ref watched, set));
        await host.SubscribeAgentsToEveryRootAsync("agents-1");
        await BoundedWait.UntilAsync(() => Volatile.Read(ref watched).Contains(agentId), $"{agentId} shown");
    }

    static async Task<List<JsonNode>> UpsertsAsync(Host host, string subscriptionId) {
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var seen = await host.SettleAsync();
        return [.. AgentChanges(seen, subscriptionId).SelectMany(c => c["params"]!["upserts"]!.AsArray()).Select(n => n!)];
    }

    [Test]
    public async Task The_servers_queue_for_an_agent_shows_on_its_entry() {
        using var host = new Host();
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");

        host.Lane.PendingInputSubject.OnNext(new("a1", [new QueuedInputItem {
            DispatchId = QueuedId, SenderUserId = "u2", Text = "run the tests", DispatchedAt = QueuedAt, DeliveryState = "rejected",
            DeliveryReason = "the agent stopped",
        }]));
        var queued = (await UpsertsAsync(host, "agents-1")).Last()["queue"]![0]!;

        await Assert.That(queued["id"]!.GetValue<Guid>()).IsEqualTo(QueuedId);
        await Assert.That(queued["text"]!.GetValue<string>()).IsEqualTo("run the tests");
        await Assert.That(queued["state"]!.GetValue<string>()).IsEqualTo("rejected");
        await Assert.That(queued["reason"]!.GetValue<string>()).IsEqualTo("the agent stopped");

        host.Lane.PendingInputSubject.OnNext(new("a1", []));
        await Assert.That((await UpsertsAsync(host, "agents-1")).Last().AsObject().ContainsKey("queue")).IsFalse();
    }

    /// <summary>A session whose join no longer stands keeps no queue, though its agent is still shown.</summary>
    [Test]
    public async Task The_queue_goes_when_the_sessions_join_no_longer_stands() {
        using var host = new Host();
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");
        host.Lane.PendingInputSubject.OnNext(new("a1", [new QueuedInputItem { DispatchId = QueuedId, Text = "hi", DispatchedAt = QueuedAt }]));
        var before = (await UpsertsAsync(host, "agents-1")).Last().AsObject();

        host.Established.OnNext(new HashSet<string>());
        var after = (await UpsertsAsync(host, "agents-1")).Last().AsObject();

        await Assert.That(before.ContainsKey("queue")).IsTrue();
        await Assert.That(after.ContainsKey("queue")).IsFalse();
    }

    /// <summary>A join's queue arrives before its grant is announced, so another session's grant changing in between
    /// does not lose it.</summary>
    [Test]
    public async Task A_queue_that_arrives_before_its_join_is_announced_is_kept() {
        using var host = new Host();
        host.Established.OnNext(new HashSet<string> { "a2" });
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");

        host.Lane.PendingInputSubject.OnNext(new("a1", [new QueuedInputItem { DispatchId = QueuedId, Text = "hi", DispatchedAt = QueuedAt }]));
        host.Established.OnNext(new HashSet<string>());
        host.Established.OnNext(new HashSet<string> { "a1" });
        var after = (await UpsertsAsync(host, "agents-1")).Last().AsObject();

        await Assert.That(after.ContainsKey("queue")).IsTrue();
    }

    /// <summary>What was read under one connection is not shown once it ends.</summary>
    [Test]
    public async Task A_sign_out_drops_the_queue_and_held_messages() {
        using var host = new Host();
        host.Held.ListHandler = _ => Task.FromResult(new HeldMessagesRead([FakeHeldMessagesApi.Message(HeldId)]));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");
        await BoundedWait.UntilAsync(() => !host.Held.Reads.IsEmpty, "the held messages read");
        host.Lane.PendingInputSubject.OnNext(new("a1", [new QueuedInputItem { DispatchId = QueuedId, Text = "hi", DispatchedAt = QueuedAt }]));
        var before = (await UpsertsAsync(host, "agents-1")).Last().AsObject();

        host.Lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut));
        var after = (await UpsertsAsync(host, "agents-1")).Last().AsObject();

        await Assert.That(before.ContainsKey("queue") && before.ContainsKey("held")).IsTrue();
        await Assert.That(after.ContainsKey("queue") || after.ContainsKey("held")).IsFalse();
    }

    [Test]
    public async Task Held_messages_are_read_for_an_agent_the_viewer_owns_and_again_when_the_server_says_they_changed() {
        using var host = new Host();
        var reads = 0;
        host.Held.ListHandler = _ => Task.FromResult(new HeldMessagesRead(
            Interlocked.Increment(ref reads) == 1 ? [FakeHeldMessagesApi.Message(HeldId)] : [FakeHeldMessagesApi.Message(HeldId, "dispatched", "sent")]));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 1, "the first read");
        var first = (await UpsertsAsync(host, "agents-1")).Last()["held"]![0]!;

        host.Lane.HeldMessagesSubject.OnNext("a1");
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 2, "the second read");
        var second = (await UpsertsAsync(host, "agents-1")).Last()["held"]![0]!;

        await Assert.That(first["id"]!.GetValue<Guid>()).IsEqualTo(HeldId);
        await Assert.That(first["sender_name"]!.GetValue<string>()).IsEqualTo("Bea");
        await Assert.That(first["state"]!.GetValue<string>()).IsEqualTo("held");
        await Assert.That(first["attachments"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That((second["state"]!.GetValue<string>(), second["outcome"]!.GetValue<string>())).IsEqualTo(("dispatched", "sent"));
    }

    /// <summary>A sender who subscribes after their message was held hears no change for it, so it is read like any other.</summary>
    [Test]
    public async Task A_sender_sees_their_held_message_on_an_agent_someone_else_owns() {
        using var host = new Host();
        host.Held.ListHandler = _ => Task.FromResult(new HeldMessagesRead([FakeHeldMessagesApi.Message(HeldId)]));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { OwnerUserId = "someone", OwnerIsViewer = false });
        await host.InitializeAsync();
        await WatchAsync(host, "r1");

        await BoundedWait.UntilAsync(() => !host.Held.Reads.IsEmpty, "the held messages read");
        await Assert.That((await UpsertsAsync(host, "agents-1")).Last()["held"]![0]!["id"]!.GetValue<Guid>()).IsEqualTo(HeldId);
    }

    /// <summary>The server lists an owner more than a sender, so a list read under one access is not shown, even once, on an
    /// entry with another.</summary>
    [Test]
    public async Task Held_messages_are_read_again_when_the_viewers_access_to_the_agent_changes() {
        using var host = new Host();
        host.Held.ListHandler = _ => Task.FromResult(new HeldMessagesRead([FakeHeldMessagesApi.Message(HeldId)]));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { OwnerUserId = "me" });
        await host.InitializeAsync();
        await WatchAsync(host, "r1");
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 1, "the first read");

        var before = (await UpsertsAsync(host, "agents-1")).Last()["held"];
        host.Held.ListHandler = _ => new TaskCompletionSource<HeldMessagesRead>().Task;

        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string> { "me" });
        var after = (await UpsertsAsync(host, "agents-1")).Last();
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 2, "the read under the new access");

        await Assert.That(before).IsNotNull();
        await Assert.That(after["owner_is_viewer"]!.GetValue<bool>()).IsTrue();
        await Assert.That(after.AsObject().ContainsKey("held")).IsFalse();
    }

    /// <summary>A read still in flight when its agent stops being shown is not kept, so a later subscriber is not handed
    /// a list read for a view that has ended.</summary>
    [Test]
    public async Task A_read_that_lands_after_its_agent_stopped_being_shown_is_dropped() {
        using var host = new Host();
        var gate = new TaskCompletionSource();
        host.Held.ListHandler = async _ => {
            await gate.Task;
            return new HeldMessagesRead([FakeHeldMessagesApi.Message(HeldId)]);
        };
        AgentMessagesSnapshot last = AgentMessagesSnapshot.Empty;
        using var _ = host.Messages.Changes.Subscribe(snapshot => Volatile.Write(ref last, snapshot));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");
        await BoundedWait.UntilAsync(() => !host.Held.Reads.IsEmpty, "the read started");

        await host.CallAsync("agents/unsubscribe", new JsonObject { ["subscription_id"] = "agents-1" });
        await BoundedWait.UntilAsync(() => host.Ide.WatchedAgents.FirstAsync().Wait().Count == 0, "a1 no longer shown");
        gate.SetResult();

        await Assert.That(Volatile.Read(ref last).Held.ContainsKey("a1")).IsFalse();
    }

    [Test]
    public async Task Discarding_a_queued_message_asks_the_server() {
        using var host = new Host();
        var discarded = new List<Guid>();
        host.Lane.DiscardHandler = id => { discarded.Add(id); return Task.FromResult(HubCallOutcome.Ok); };
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/discard_queued", Discard("a1", QueuedId)))).IsEqualTo("discarded");
        await Assert.That(discarded).IsEquivalentTo([QueuedId]);
    }

    [Test]
    public async Task A_queued_message_the_agent_already_has_is_refused_as_taken() {
        using var host = new Host();
        host.Lane.DiscardHandler = _ => Task.FromResult(HubCallOutcome.Failed($"{QueuedInputDiscard.AlreadyTaken}."));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/discard_queued", Discard("a1", QueuedId)), "already_taken");
    }

    [Test]
    public async Task The_owner_approving_a_held_message_answers_where_it_now_stands_and_reads_the_list_again() {
        using var host = new Host();
        host.Held.ListHandler = _ => Task.FromResult(new HeldMessagesRead([FakeHeldMessagesApi.Message(HeldId)]));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 1, "the first read");
        await UpsertsAsync(host, "agents-1");

        host.Held.ListHandler = _ => new TaskCompletionSource<HeldMessagesRead>().Task;
        var reply = await host.CallAsync("agents/decide_held", Decide("a1", HeldId, "approve"));
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 2, "the read after the decision");
        var shown = (await UpsertsAsync(host, "agents-1")).Last()["held"]![0]!;

        await Assert.That(Outcome(reply)).IsEqualTo("dispatched");
        await Assert.That(host.Held.Decisions).IsEquivalentTo([(HeldId, HeldMessageDecision.Approve)]);
        await Assert.That(shown["state"]!.GetValue<string>()).IsEqualTo("dispatched");
    }

    /// <summary>A message the server says was already decided is no longer offered, though how it was decided waits for
    /// the list read again.</summary>
    [Test]
    public async Task A_message_already_decided_is_no_longer_shown_as_waiting() {
        using var host = new Host();
        host.Held.ListHandler = _ => Task.FromResult(new HeldMessagesRead([FakeHeldMessagesApi.Message(HeldId)]));
        host.Held.DecideHandler = _ => Task.FromResult(new HeldMessageDecisionOutcome(HeldMessageDecisionKind.AlreadyDecided));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");
        await BoundedWait.UntilAsync(() => host.Held.Reads.Count == 1, "the first read");
        await UpsertsAsync(host, "agents-1");

        host.Held.ListHandler = _ => new TaskCompletionSource<HeldMessagesRead>().Task;
        await ControlRefusedAsync(await host.CallAsync("agents/decide_held", Decide("a1", HeldId, "approve")), "already_decided");
        var after = (await UpsertsAsync(host, "agents-1")).Last().AsObject();

        await Assert.That(after.ContainsKey("held")).IsFalse();
    }

    /// <summary>Only the owner approves or rejects, and only a sender withdraws; neither is sent for the other.</summary>
    [Test]
    public async Task A_decision_the_viewer_cannot_make_is_refused_before_it_is_sent() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), RemoteAgent("r1") with { OwnerUserId = "someone", OwnerIsViewer = false }]);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/decide_held", Decide("a1", HeldId, "withdraw")), "not_sender");
        await ControlRefusedAsync(await host.CallAsync("agents/decide_held", Decide("r1", HeldId, "approve")), "not_owner");
        await ControlRefusedAsync(await host.CallAsync("agents/decide_held", Decide("r1", HeldId, "reject")), "not_owner");
        await Assert.That(host.Held.Decisions).IsEmpty();

        await Assert.That(Outcome(await host.CallAsync("agents/decide_held", Decide("r1", HeldId, "withdraw")))).IsEqualTo("dispatched");
    }

    [Test]
    [Arguments(HeldMessageDecisionKind.AlreadyDecided, "already_decided")]
    [Arguments(HeldMessageDecisionKind.QuestionPending, "question_pending")]
    [Arguments(HeldMessageDecisionKind.NotFound, "not_found")]
    [Arguments(HeldMessageDecisionKind.NotOwner, "not_owner")]
    [Arguments(HeldMessageDecisionKind.Unauthorized, "not_signed_in")]
    [Arguments(HeldMessageDecisionKind.Unreachable, "server_unreachable")]
    public async Task A_decision_the_server_refuses_says_why(HeldMessageDecisionKind kind, string code) {
        using var host = new Host();
        host.Held.DecideHandler = _ => Task.FromResult(new HeldMessageDecisionOutcome(kind));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/decide_held", Decide("a1", HeldId, "reject")), code);
    }

    [Test]
    public async Task A_withdrawal_the_server_refuses_names_the_sender() {
        using var host = new Host();
        host.Held.DecideHandler = _ => Task.FromResult(new HeldMessageDecisionOutcome(HeldMessageDecisionKind.NotOwner));
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { OwnerUserId = "someone", OwnerIsViewer = false });
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/decide_held", Decide("r1", HeldId, "withdraw")), "not_sender");
    }

    /// <summary>The server's rights say who owns an agent even where its listing has not said so yet.</summary>
    [Test]
    public async Task The_servers_rights_make_the_viewer_the_owner() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { OwnerIsViewer = null, ViewerRights = new AgentViewerRightsDto { IsOwner = true } });
        await host.InitializeAsync();

        await Assert.That(Outcome(await host.CallAsync("agents/decide_held", Decide("r1", HeldId, "approve")))).IsEqualTo("dispatched");
    }

    /// <summary>A queued message the server sent with no id cannot be addressed, so none is put on the wire.</summary>
    [Test]
    public async Task A_queued_message_without_an_id_shows_without_one() {
        using var host = new Host();
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await WatchAsync(host, "a1");

        host.Lane.PendingInputSubject.OnNext(new("a1", [new QueuedInputItem { Text = "hi", DispatchedAt = QueuedAt }]));
        var queued = (await UpsertsAsync(host, "agents-1")).Last()["queue"]![0]!.AsObject();

        await Assert.That(queued.ContainsKey("id")).IsFalse();
        await InvalidParamsAsync(await host.CallAsync("agents/discard_queued", Discard("a1", Guid.Empty)));
    }

    static async Task InvalidParamsAsync(JsonObject reply) =>
        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);

    [Test]
    public async Task A_decision_kcap_ide_does_not_know_is_invalid() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/decide_held", Decide("a1", HeldId, "maybe"));

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Held.Decisions).IsEmpty();
    }
}
