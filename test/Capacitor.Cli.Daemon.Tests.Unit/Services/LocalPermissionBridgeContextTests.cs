using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Daemon.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A context token forwards its agent's read_log call, stamped with the agent the token was minted for.
public class LocalPermissionBridgeContextTests {
    static readonly ContextLogReadResponse Ok = new(ContextLogReadOutcomes.Ok, "", null, "0", false);

    sealed class Harness : IAsyncDisposable {
        public Harness(ILogger<LocalPermissionBridge>? logger = null) =>
            Bridge = new(Server, logger ?? NullLogger<LocalPermissionBridge>.Instance, EphemeralLoopbackPortSource.Instance, TimeProvider.System,
                decisionLog: new PermissionDecisionLog(Tmp.Path, NullLogger.Instance));

        public TempDir Tmp { get; } = new();

        public string[] DecisionLines() {
            var path = Tmp.PathTo("permission-decisions.jsonl");
            return File.Exists(path) ? File.ReadAllLines(path) : [];
        }

        public FakeServerConnection Server { get; } = new(respond: null);
        public LocalPermissionBridge Bridge { get; }

        public HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(5) };
        public List<ContextLogReadRequest> Captured { get; } = [];
        public ContextLogReadResponse Answer { get; set; } = Ok;

        public Task<ContextLogReadResponse> Capture(ContextLogReadRequest request, CancellationToken ct) {
            lock (Captured) Captured.Add(request);
            return Task.FromResult(Answer);
        }

        public static Task<GroupChatReplyResponse> Reply(GroupChatReplyRequest request, CancellationToken ct) =>
            Task.FromResult(new GroupChatReplyResponse(GroupChatReplyOutcomes.Accepted, null));

        public Task<HttpResponseMessage> Post(string url, string body) =>
            Client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

        public async ValueTask DisposeAsync() { await Bridge.DisposeAsync(); Client.Dispose(); Tmp.Dispose(); }
    }

    static async Task<Harness> StartedAsync(ILogger<LocalPermissionBridge>? logger = null) {
        var h = new Harness(logger);
        await h.Bridge.StartAsync(CancellationToken.None);
        return h;
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_body_agent_id_is_overwritten_by_the_tokens() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"agent_id":"agent-b","from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(h.Captured.Single().AgentId).IsEqualTo("agent-a");
        await Assert.That(h.Captured.Single().From).IsEqualTo("1");
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_body_is_forwarded_whole() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}",
            """{"from":"3","to":"9","filter":{"authors":["ann"],"kinds":["message"],"text":"deploy"}}""");

        var request = h.Captured.Single();
        await Assert.That(request.To).IsEqualTo("9");
        await Assert.That(request.Filter!.Value.Authors!).IsEquivalentTo(["ann"]);
        await Assert.That(request.Filter!.Value.Kinds!).IsEquivalentTo(["message"]);
        await Assert.That(request.Filter!.Value.Text).IsEqualTo("deploy");
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_revoked_token_404s() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);
        h.Bridge.RevokeContextToken(url);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(h.Captured).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task Another_agents_token_reads_as_that_agent_only() {
        await using var h = await StartedAsync();
        var a = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);
        var b = h.Bridge.RegisterContextToken("agent-b", h.Capture, clock: null, Harness.Reply);

        using var fromB = await h.Post($"{b}{ContextServerWire.ReadLogLeaf}", """{"agent_id":"agent-a"}""");
        using var fromA = await h.Post($"{a}{ContextServerWire.ReadLogLeaf}", """{"agent_id":"agent-b"}""");

        await Assert.That(a).IsNotEqualTo(b);
        await Assert.That(h.Captured.Select(r => r.AgentId)).IsEquivalentTo(["agent-b", "agent-a"]);
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_context_token_cannot_reach_the_flow_result_relay() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);

        using var flowResult  = await h.Post($"{url}/flow-result", "{}");
        using var permission  = await h.Post($"{url}/claude/permission-request", """{"session_id":"abc","tool_name":"Bash"}""");
        using var sessionStart = await h.Post($"{url}/claude/session-start", """{"session_id":"abc"}""");

        await Assert.That(flowResult.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(permission.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(sessionStart.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task Neither_the_shared_nor_a_reviewer_token_reaches_the_read_log_route() {
        await using var h = await StartedAsync();
        h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);
        var reviewer = h.Bridge.RegisterReviewerToken(["kcap-review"]);

        using var shared     = await h.Post($"{h.Bridge.BaseUrl}{ContextServerWire.ReadLogLeaf}", "{}");
        using var asReviewer = await h.Post($"{reviewer}{ContextServerWire.ReadLogLeaf}", "{}");

        await Assert.That(shared.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(asReviewer.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(h.Captured).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task An_oversized_body_is_refused() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);
        var oversized = "{\"from\":\"1\",\"filter\":{\"text\":\"" + new string('x', 17 * 1024) + "\"}}";

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", oversized);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(h.Captured).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    [Arguments("not json")]
    [Arguments("""{"from":7}""")]
    [Arguments("null")]
    public async Task A_malformed_body_is_refused(string body) {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", body);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(h.Captured).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_answer_is_the_hub_response_verbatim() {
        await using var h = await StartedAsync();
        h.Answer = new ContextLogReadResponse(ContextLogReadOutcomes.Ok, "text", "9", "12", true);
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", "{}");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(root.GetProperty("outcome").GetString()).IsEqualTo("ok");
        await Assert.That(root.GetProperty("text").GetString()).IsEqualTo("text");
        await Assert.That(root.GetProperty("next_from").GetString()).IsEqualTo("9");
        await Assert.That(root.GetProperty("through").GetString()).IsEqualTo("12");
        await Assert.That(root.GetProperty("truncated").GetBoolean()).IsTrue();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_read_advances_the_agents_activity_clock() {
        await using var h = await StartedAsync();
        var clock = new AgentActivityClock(TimeProvider.System);
        var before = clock.ActivitySeq;
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", "{}");

        await Assert.That(clock.ActivitySeq).IsGreaterThan(before);
    }

    /// The server being unreachable is a dead dependency, not a bug: the read answers 503, which the tool shows as
    /// unavailable, and nothing is logged as an error.
    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_read_while_the_server_is_disconnected_answers_503_without_an_error() {
        var logger = new CapturingLogger<LocalPermissionBridge>();
        await using var h = await StartedAsync(logger);
        var url = h.Bridge.RegisterContextToken(
            "agent-a", (_, _) => Task.FromException<ContextLogReadResponse>(new InvalidOperationException("The connection is not active")),
            clock: null, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(logger.Entries.Where(e => e.Level >= LogLevel.Warning)).IsEmpty();
    }

    /// A hub failure on a live connection, or a server that never answers within the budget, is the server's problem, not
    /// the bridge's: the read answers 503 and the agent hears the log is unavailable before its own tool timeout.
    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_read_the_connected_server_fails_or_holds_answers_503(bool hubFails) {
        await using var h = await StartedAsync();
        h.Server.State          = HubConnectionState.Connected;
        h.Bridge.ReadLogBudget  = TimeSpan.FromMilliseconds(200);
        var url = h.Bridge.RegisterContextToken("agent-a",
            hubFails
                ? (_, _) => Task.FromException<ContextLogReadResponse>(new HubException("Failed to invoke 'ReadContextLog'."))
                : async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Ok; },
            clock: null, Harness.Reply);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    }

    const string ServerId = "kcap-context-0123456789abcdef0123456789abcdef";
    const string Session  = "6ba7b8109dad11d180b400c04fd430c8";

    static async Task<string> HookBehaviorAsync(Harness h, string vendor, string toolName) {
        using var response = await h.Client.PostAsync($"{h.Bridge.BaseUrl}/{vendor}/permission-request",
            JsonContent.Create(new { session_id = Session, tool_name = toolName, agent_id = "agent-a", cwd = "/repo" }));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("decision").GetProperty("behavior").GetString()!;
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    [Arguments("codex")]
    [Arguments("claude")]
    public async Task The_reserved_read_is_approved_for_an_agent_launched_with_it(string vendor) {
        await using var h = await StartedAsync();
        h.Bridge.AttributeHandler = _ => new AttributedAgent("agent-a", ContextServerId: ServerId);

        var behavior = await HookBehaviorAsync(h, vendor, $"mcp__{ServerId}__read_log");

        await Assert.That(behavior).IsEqualTo("allow");
        await Assert.That(h.Server.Calls).IsEmpty();
        await Assert.That(h.DecisionLines().Single()).Contains($"\"source\":\"{PermissionSettlements.SourceReservedContext}\"");
    }

    /// A prompt here reaches the server leg, whose fake answers allow; the call it records is what tells it from an approval.
    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    [Arguments(ServerId, "mcp__kcap-context__read_log")]
    [Arguments(ServerId, "mcp__kcap-context-ffffffffffffffffffffffffffffffff__read_log")]
    [Arguments(null, $"mcp__{ServerId}__read_log")]
    public async Task Any_other_server_or_an_agent_launched_without_it_gets_a_prompt(string? launchedWith, string toolName) {
        await using var h = await StartedAsync();
        h.Bridge.AttributeHandler = _ => new AttributedAgent("agent-a", ContextServerId: launchedWith);

        await HookBehaviorAsync(h, "codex", toolName);

        await Assert.That(h.Server.Calls.Select(c => c.ToolName ?? "")).IsEquivalentTo([toolName]);
    }
}
