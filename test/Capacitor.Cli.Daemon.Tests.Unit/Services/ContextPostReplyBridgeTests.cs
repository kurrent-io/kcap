using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Daemon.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A context token forwards its agent's post_reply as the agent it was minted for, whatever the body says, and a reply
/// the server cannot take answers 503 so the tool can say the transcript will carry it.
public class ContextPostReplyBridgeTests {
    const string TurnId = "6f1c2b4e-0a7d-4d55-9a3e-1c2d3e4f5a6b";

    static readonly ContextLogReadResponse NoRead = new(ContextLogReadOutcomes.Ok, "", null, "0", false);

    sealed class Rig : IAsyncDisposable {
        Rig() =>
            Bridge = new(Server, NullLogger<LocalPermissionBridge>.Instance, EphemeralLoopbackPortSource.Instance, TimeProvider.System,
                decisionLog: new PermissionDecisionLog(Tmp.Path, NullLogger.Instance));

        public static async Task<Rig> StartAsync() {
            var rig = new Rig();
            await rig.Bridge.StartAsync(CancellationToken.None);
            return rig;
        }

        public TempDir Tmp { get; } = new();
        public FakeServerConnection Server { get; } = new(respond: null);
        public LocalPermissionBridge Bridge { get; }
        public HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(5) };

        public List<GroupChatReplyRequest> Replies { get; } = [];
        public GroupChatReplyResponse Answer { get; set; } = new(GroupChatReplyOutcomes.Accepted, null);

        public static Task<ContextLogReadResponse> ReadLog(ContextLogReadRequest request, CancellationToken ct) => Task.FromResult(NoRead);

        public Task<GroupChatReplyResponse> PostReply(GroupChatReplyRequest request, CancellationToken ct) {
            lock (Replies) Replies.Add(request);
            return Task.FromResult(Answer);
        }

        public Task<HttpResponseMessage> PostAsync(string url, string body) =>
            Client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

        public async ValueTask DisposeAsync() { await Bridge.DisposeAsync(); Client.Dispose(); Tmp.Dispose(); }
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_bridge_overwrites_the_body_agent_id() {
        await using var rig = await Rig.StartAsync();
        var url = rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null, rig.PostReply);

        using var response = await rig.PostAsync(url + ContextServerWire.PostReplyLeaf,
            $$"""{"turn_id":"{{TurnId}}","text":"x","agent_id":"agent-m"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var reply = rig.Replies.Single();
        await Assert.That(reply.AgentId).IsEqualTo("agent-g1");
        await Assert.That(reply.TurnId).IsEqualTo(Guid.Parse(TurnId));
        await Assert.That(reply.Text).IsEqualTo("x");
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_servers_answer_is_returned_as_is() {
        await using var rig = await Rig.StartAsync();
        rig.Answer = new(GroupChatReplyOutcomes.TurnNotOpen, "settled");
        var url = rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null, rig.PostReply);

        using var response = await rig.PostAsync(url + ContextServerWire.PostReplyLeaf, $$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("outcome").GetString()).IsEqualTo("turn_not_open");
        await Assert.That(body.RootElement.GetProperty("detail").GetString()).IsEqualTo("settled");
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_revoked_token_forwards_nothing() {
        await using var rig = await Rig.StartAsync();
        var url = rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null, rig.PostReply);
        rig.Bridge.RevokeContextToken(url);

        using var response = await rig.PostAsync(url + ContextServerWire.PostReplyLeaf, $$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(rig.Replies).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task Neither_the_shared_nor_a_reviewer_token_reaches_the_reply_route() {
        await using var rig = await Rig.StartAsync();
        rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null, rig.PostReply);
        var reviewer = rig.Bridge.RegisterReviewerToken(["kcap-review"]);
        var body     = $$"""{"turn_id":"{{TurnId}}","text":"x"}""";

        using var shared     = await rig.PostAsync(rig.Bridge.BaseUrl + ContextServerWire.PostReplyLeaf, body);
        using var asReviewer = await rig.PostAsync(reviewer + ContextServerWire.PostReplyLeaf, body);

        await Assert.That(shared.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(asReviewer.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(rig.Replies).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    [Arguments("""{"text":"x"}""")]
    [Arguments($$"""{"turn_id":"{{TurnId}}"}""")]
    [Arguments("""{"turn_id":"not-a-uuid","text":"x"}""")]
    [Arguments("not json")]
    public async Task A_body_without_a_turn_id_and_text_is_refused_and_forwards_nothing(string body) {
        await using var rig = await Rig.StartAsync();
        var url = rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null, rig.PostReply);

        using var response = await rig.PostAsync(url + ContextServerWire.PostReplyLeaf, body);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(rig.Replies).IsEmpty();
    }

    /// The forward retries across connection drops until the reply budget runs out; the agent is then told its
    /// transcript carries the answer rather than being held past its own tool timeout.
    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_reply_the_server_cannot_take_within_the_budget_answers_503() {
        await using var rig = await Rig.StartAsync();
        rig.Bridge.PostReplyBudget = TimeSpan.FromMilliseconds(200);
        var url = rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null,
            async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return default; });

        using var response = await rig.PostAsync(url + ContextServerWire.PostReplyLeaf, $$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_server_without_the_hub_method_answers_503() {
        await using var rig = await Rig.StartAsync();
        var url = rig.Bridge.RegisterContextToken("agent-g1", Rig.ReadLog, clock: null,
            (_, _) => Task.FromException<GroupChatReplyResponse>(
                new HubException("Failed to invoke 'PostGroupChatReply' due to an error on the server. HubException: Method does not exist.")));

        using var response = await rig.PostAsync(url + ContextServerWire.PostReplyLeaf, $$"""{"turn_id":"{{TurnId}}","text":"x"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    }

    const string ServerId = "kcap-context-0123456789abcdef0123456789abcdef";

    /// The PTY hook arm: a reply on the agent's own reserved server is approved without a prompt, like read_log.
    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    [Arguments("codex")]
    [Arguments("claude")]
    public async Task The_reserved_reply_is_approved_for_an_agent_launched_with_it(string vendor) {
        await using var rig = await Rig.StartAsync();
        rig.Bridge.AttributeHandler = _ => new AttributedAgent("agent-g1", ContextServerId: ServerId);

        using var response = await rig.Client.PostAsync($"{rig.Bridge.BaseUrl}/{vendor}/permission-request",
            JsonContent.Create(new {
                session_id = "6ba7b8109dad11d180b400c04fd430c8", tool_name = $"mcp__{ServerId}__post_reply", agent_id = "agent-g1", cwd = "/repo"
            }));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        await Assert.That(doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("behavior").GetString())
            .IsEqualTo("allow");
        await Assert.That(rig.Server.Calls).IsEmpty();
    }
}
