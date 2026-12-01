using System.Net;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A context token forwards its agent's read_log call, stamped with the agent the token was minted for.
public class LocalPermissionBridgeContextTests {
    static readonly ContextLogReadResponse Ok = new(ContextLogReadOutcomes.Ok, "", null, "0", false);

    sealed class Harness(ILogger<LocalPermissionBridge>? logger = null) : IAsyncDisposable {
        public LocalPermissionBridge Bridge { get; } = new(
            new FakeServerConnection(respond: null), logger ?? NullLogger<LocalPermissionBridge>.Instance,
            EphemeralLoopbackPortSource.Instance, TimeProvider.System);

        public HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(5) };
        public List<ContextLogReadRequest> Captured { get; } = [];
        public ContextLogReadResponse Answer { get; set; } = Ok;

        public Task<ContextLogReadResponse> Capture(ContextLogReadRequest request, CancellationToken ct) {
            lock (Captured) Captured.Add(request);
            return Task.FromResult(Answer);
        }

        public Task<HttpResponseMessage> Post(string url, string body) =>
            Client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

        public async ValueTask DisposeAsync() { await Bridge.DisposeAsync(); Client.Dispose(); }
    }

    static async Task<Harness> StartedAsync(ILogger<LocalPermissionBridge>? logger = null) {
        var h = new Harness(logger);
        await h.Bridge.StartAsync(CancellationToken.None);
        return h;
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_body_agent_id_is_overwritten_by_the_tokens() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"agent_id":"agent-b","from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(h.Captured.Single().AgentId).IsEqualTo("agent-a");
        await Assert.That(h.Captured.Single().From).IsEqualTo("1");
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_body_is_forwarded_whole() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);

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
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);
        h.Bridge.RevokeContextToken(url);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(h.Captured).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task Another_agents_token_reads_as_that_agent_only() {
        await using var h = await StartedAsync();
        var a = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);
        var b = h.Bridge.RegisterContextToken("agent-b", h.Capture, clock: null);

        using var fromB = await h.Post($"{b}{ContextServerWire.ReadLogLeaf}", """{"agent_id":"agent-a"}""");
        using var fromA = await h.Post($"{a}{ContextServerWire.ReadLogLeaf}", """{"agent_id":"agent-b"}""");

        await Assert.That(a).IsNotEqualTo(b);
        await Assert.That(h.Captured.Select(r => r.AgentId)).IsEquivalentTo(["agent-b", "agent-a"]);
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task A_context_token_cannot_reach_the_flow_result_relay() {
        await using var h = await StartedAsync();
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);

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
        h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);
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
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);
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
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", body);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(h.Captured).IsEmpty();
    }

    [Test, NotInParallel(nameof(LocalPermissionBridgeContextTests))]
    public async Task The_answer_is_the_hub_response_verbatim() {
        await using var h = await StartedAsync();
        h.Answer = new ContextLogReadResponse(ContextLogReadOutcomes.Ok, "text", "9", "12", true);
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock: null);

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
        var url = h.Bridge.RegisterContextToken("agent-a", h.Capture, clock);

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
            clock: null);

        using var response = await h.Post($"{url}{ContextServerWire.ReadLogLeaf}", """{"from":"1"}""");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(logger.Entries.Where(e => e.Level >= LogLevel.Warning)).IsEmpty();
    }
}
