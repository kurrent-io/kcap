using System.Net;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class LanguageServerClientTests {
    const string Csrf = "tok-123";

    static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    static byte[] Frame(byte flag, string json) {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame   = new byte[5 + payload.Length];
        frame[0] = flag;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), payload.Length);
        payload.CopyTo(frame, 5);

        return frame;
    }

    static LanguageServerClient Client(RecordingHandler handler) =>
        new(new HttpClient(handler, disposeHandler: false), 4242, Csrf);

    [Test]
    public async Task Sends_csrf_header_and_json() {
        var handler = new RecordingHandler(_ => Reply("""{"ok":true}"""));

        var result = await Client(handler).CallAsync("GetStatus", Json("{}"), CancellationToken.None);

        await Assert.That(result.GetProperty("ok").GetBoolean()).IsTrue();
        await Assert.That(handler.Requests[0].Uri)
            .IsEqualTo("http://127.0.0.1:4242/exa.language_server_pb.LanguageServerService/GetStatus");
        await Assert.That(handler.Requests[0].Csrf).IsEqualTo(Csrf);
        await Assert.That(handler.Requests[0].ContentType).IsEqualTo("application/json");
    }

    [Test]
    public async Task Non_200_throws_rpc_exception_with_method_status_body() {
        var handler = new RecordingHandler(_ => Reply("denied", HttpStatusCode.Forbidden));

        var ex = await Assert.ThrowsAsync<LanguageServerRpcException>(async () =>
            await Client(handler).CallAsync("GetStatus", Json("{}"), CancellationToken.None));

        await Assert.That(ex!.Method).IsEqualTo("GetStatus");
        await Assert.That(ex.Status).IsEqualTo(403);
        await Assert.That(ex.Body).IsEqualTo("denied");
    }

    [Test]
    public async Task Rpc_exception_caps_the_body() {
        var ex = new LanguageServerRpcException("M", 500, new string('x', 5000));

        await Assert.That(ex.Body.Length).IsEqualTo(2048);
    }

    [Test]
    public async Task Stream_decodes_connect_envelopes_and_stops_at_end_frame() {
        var body = Frame(0, """{"a":1}""").Concat(Frame(0, """{"a":2}""")).Concat(Frame(2, "{}"))
            .Concat(Frame(0, """{"a":3}""")).ToArray();
        var handler = new RecordingHandler(_ => Reply(body));

        var seen = new List<int>();
        await foreach (var el in Client(handler).StreamAsync("StreamX", Json("{}"), CancellationToken.None))
            seen.Add(el.GetProperty("a").GetInt32());

        await Assert.That(seen).IsEquivalentTo([1, 2]);
        await Assert.That(handler.Requests[0].ContentType).IsEqualTo("application/connect+json");
        await Assert.That(handler.Requests[0].Csrf).IsEqualTo(Csrf);
        await Assert.That(handler.Requests[0].Body.Length).IsEqualTo(5 + 2);
        await Assert.That(handler.Requests[0].Body[0]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task Stream_end_frame_with_error_throws() {
        var body    = Frame(0, """{"a":1}""").Concat(Frame(2, """{"error":{"code":"internal","message":"boom"}}""")).ToArray();
        var handler = new RecordingHandler(_ => Reply(body));

        var ex = await Assert.ThrowsAsync<LanguageServerRpcException>(async () => {
            await foreach (var _ in Client(handler).StreamAsync("StreamX", Json("{}"), CancellationToken.None)) { }
        });

        await Assert.That(ex!.Body).Contains("boom");
    }

    [Test]
    public async Task StartCascade_sends_SDK_source_and_workspace() {
        var handler = new RecordingHandler(_ => Reply("""{"cascadeId":"c1"}"""));

        var id = await Client(handler).StartCascadeAsync("file:///w", CancellationToken.None);

        await Assert.That(id).IsEqualTo("c1");
        var sent = Json(Encoding.UTF8.GetString(handler.Requests[0].Body));
        await Assert.That(sent.GetProperty("source").GetString()).IsEqualTo("CORTEX_TRAJECTORY_SOURCE_SDK");
        await Assert.That(sent.GetProperty("workspaceUris")[0].GetString()).IsEqualTo("file:///w");
    }

    [Test]
    public async Task GetAuthStatus_is_false_when_auth_result_is_missing_or_empty() {
        foreach (var (reply, expected) in new[] {
            ("""{"authResult":{"hasValidAuth":true}}""", true), ("""{"authResult":{}}""", false), ("{}", false)
        }) {
            var client = Client(new RecordingHandler(_ => Reply(reply)));

            await Assert.That(await client.GetAuthStatusAsync(CancellationToken.None)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Model_catalog_maps_label_and_model_id() {
        var handler = new RecordingHandler(_ => Reply(
            """{"clientModelConfigs":[{"label":"Gemini 4 Carbon (Medium)","modelOrAlias":{"model":"MODEL_PLACEHOLDER_M12"}},{"label":"x"}]}"""));

        var models = await Client(handler).GetModelCatalogAsync(CancellationToken.None);

        await Assert.That(models.Count).IsEqualTo(1);
        await Assert.That(models[0].Label).IsEqualTo("Gemini 4 Carbon (Medium)");
        await Assert.That(models[0].ModelId).IsEqualTo("MODEL_PLACEHOLDER_M12");
    }

    [Test]
    public async Task Mcp_servers_count_only_with_tools() {
        var handler = new RecordingHandler(_ => Reply(
            """{"states":[{"spec":{"serverName":"probe"},"tools":[{}]},{"spec":{"serverName":"empty"},"tools":[]},{"spec":{"serverName":"none"}}]}"""));

        var servers = await Client(handler).GetMcpServersWithToolsAsync(CancellationToken.None);

        await Assert.That(servers.Count).IsEqualTo(1);
        await Assert.That(servers.Contains("probe")).IsTrue();
    }

    [Test]
    public async Task Send_posts_text_and_requested_model() {
        var handler = new RecordingHandler(_ => Reply("{}"));

        await Client(handler).SendAsync("c1", "hi", "M1", CancellationToken.None);

        var sent = Json(Encoding.UTF8.GetString(handler.Requests[0].Body));
        await Assert.That(sent.GetProperty("cascadeId").GetString()).IsEqualTo("c1");
        await Assert.That(sent.GetProperty("items")[0].GetProperty("text").GetString()).IsEqualTo("hi");
        await Assert.That(sent.GetProperty("cascadeConfig").GetProperty("plannerConfig").GetProperty("requestedModel")
            .GetProperty("model").GetString()).IsEqualTo("M1");
    }

    [Test]
    public async Task AnswerPermission_reads_trajectory_and_omits_null_deny_instruction() {
        var handler = new RecordingHandler(r =>
            r.Uri.EndsWith("GetCascadeTrajectory") ? Reply("""{"trajectory":{"trajectoryId":"t9"}}""") : Reply("{}"));

        await Client(handler).AnswerPermissionAsync("c1", 7, true, null, CancellationToken.None);
        await Client(handler).AnswerPermissionAsync("c1", 7, false, "no", CancellationToken.None);

        var allow = Json(Encoding.UTF8.GetString(handler.Requests[1].Body)).GetProperty("interaction");
        await Assert.That(allow.GetProperty("trajectoryId").GetString()).IsEqualTo("t9");
        await Assert.That(allow.GetProperty("stepIndex").GetUInt32()).IsEqualTo(7u);
        await Assert.That(allow.GetProperty("permission").GetProperty("allow").GetBoolean()).IsTrue();
        await Assert.That(allow.GetProperty("permission").TryGetProperty("userDenyInstruction", out _)).IsFalse();

        var deny = Json(Encoding.UTF8.GetString(handler.Requests[3].Body)).GetProperty("interaction").GetProperty("permission");
        await Assert.That(deny.GetProperty("allow").GetBoolean()).IsFalse();
        await Assert.That(deny.GetProperty("userDenyInstruction").GetString()).IsEqualTo("no");
    }

    [Test]
    public async Task Cancel_kills_background_tasks() {
        var handler = new RecordingHandler(_ => Reply("{}"));

        await Client(handler).CancelAsync("c1", CancellationToken.None);

        var sent = Json(Encoding.UTF8.GetString(handler.Requests[0].Body));
        await Assert.That(sent.GetProperty("killBackgroundTasks").GetBoolean()).IsTrue();
        await Assert.That(handler.Requests[0].Uri).EndsWith("/CancelCascadeInvocation");
    }

    static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        Reply(Encoding.UTF8.GetBytes(body), status);

    static HttpResponseMessage Reply(byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new ByteArrayContent(body) };

    sealed record Seen(string Uri, string? Csrf, string? ContentType, byte[] Body);

    sealed class RecordingHandler(Func<Seen, HttpResponseMessage> respond) : HttpMessageHandler {
        public List<Seen> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var seen = new Seen(
                request.RequestUri!.ToString(),
                request.Headers.TryGetValues("x-codeium-csrf-token", out var v) ? v.Single() : null,
                request.Content?.Headers.ContentType?.MediaType,
                body
            );
            Requests.Add(seen);

            return respond(seen);
        }
    }
}
