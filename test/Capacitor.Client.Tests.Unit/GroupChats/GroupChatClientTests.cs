using System.Net;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;

namespace Capacitor.Client.Tests.Unit.GroupChats;

public class GroupChatClientTests {
    const string Server = "https://kcap.example/";

    static readonly CreateGroupChatRequestDto      Create = new() { HostAgentId = "agent-1", Vendor = "codex" };
    static readonly PostGroupChatMessageRequestDto Post   = new() { MessageId = Guid.Parse("6f1c0000-0000-0000-0000-000000000001"), Text = "hi" };

    [Test]
    public async Task A_refusal_carries_its_code() {
        var client = Build(Respond(HttpStatusCode.UnprocessableEntity, """{"code":"shared_workspace_unsupported","reason":"x"}"""));

        var call = await client.CreateAsync(Create, CancellationToken.None);

        await Assert.That(call.Kind).IsEqualTo(GroupChatCallKind.Refused);
        await Assert.That(call.Code).IsEqualTo(GroupChatRefusalCodes.SharedWorkspaceUnsupported);
    }

    [Test]
    public async Task A_bad_request_is_a_refusal_too() {
        var call = await Build(Respond(HttpStatusCode.BadRequest, """{"code":"invalid_request","reason":"x"}""")).PostAsync("g1", Post, default);

        await Assert.That(call.Kind).IsEqualTo(GroupChatCallKind.Refused);
        await Assert.That(call.Code).IsEqualTo(GroupChatRefusalCodes.InvalidRequest);
    }

    [Test]
    public async Task A_refusal_without_a_readable_body_is_unknown() =>
        await Assert.That((await Build(Respond(HttpStatusCode.UnprocessableEntity, "<html/>")).PostAsync("g1", Post, default)).Kind)
            .IsEqualTo(GroupChatCallKind.Unknown);

    [Test]
    public async Task A_hidden_group_reads_as_not_found() =>
        await Assert.That((await Build(Respond(HttpStatusCode.NotFound, "")).GetAsync("g1", default)).Kind).IsEqualTo(GroupChatCallKind.NotFound);

    [Test]
    [Arguments(HttpStatusCode.Forbidden, GroupChatCallKind.Forbidden)]
    [Arguments(HttpStatusCode.Unauthorized, GroupChatCallKind.Unauthorized)]
    [Arguments(HttpStatusCode.InternalServerError, GroupChatCallKind.Unknown)]
    [Arguments(HttpStatusCode.Conflict, GroupChatCallKind.Unknown)]
    public async Task A_status_maps_to_its_kind(HttpStatusCode status, GroupChatCallKind expected) =>
        await Assert.That((await Build(Respond(status, "")).PostAsync("g1", Post, default)).Kind).IsEqualTo(expected);

    [Test]
    public async Task An_identical_retry_is_ok() {
        var call = await Build(Respond(HttpStatusCode.OK, """{"group_id":"g1","message_id":"6f1c0000-0000-0000-0000-000000000001"}""")).PostAsync("g1", Post, default);

        await Assert.That(call.Kind).IsEqualTo(GroupChatCallKind.Ok);
        await Assert.That(call.Value!.MessageId).IsEqualTo(Post.MessageId);
    }

    [Test]
    public async Task A_dropped_connection_is_unknown_not_refused() =>
        await Assert.That((await Build(Throw(new HttpRequestException())).PostAsync("g1", Post, default)).Kind).IsEqualTo(GroupChatCallKind.Unknown);

    /// <summary>A failure reaches the log the app injects, with what failed and why.</summary>
    [Test]
    public async Task A_failed_call_goes_to_the_injected_log() {
        var logged = new List<(string Event, (string Key, string? Value)[] Fields)>();
        var client = new GroupChatClient(
            new RecordingCapacitorHttpClient(Throw(new HttpRequestException("refused"))), () => Server, (evt, fields) => logged.Add((evt, fields)));

        await client.PostAsync("g1", Post, default);

        var (evt, fields) = logged.Single();
        await Assert.That(evt).IsEqualTo("group_chat_call_failed");
        await Assert.That(fields).Contains(("exception_type", nameof(HttpRequestException)));
        await Assert.That(fields).Contains(("detail", "refused"));
    }

    [Test]
    public async Task A_signed_out_lane_is_unauthorized_and_sends_nothing() {
        var stub = Respond(HttpStatusCode.OK, "{}");
        var client = new GroupChatClient(new RecordingCapacitorHttpClient(stub, AuthStatus.NotAuthenticated), () => Server);

        var call = await client.GetAsync("g1", default);

        await Assert.That(call.Kind).IsEqualTo(GroupChatCallKind.Unauthorized);
        await Assert.That(stub.Requests).IsEmpty();
    }

    [Test]
    public async Task No_server_url_is_unknown() =>
        await Assert.That((await new GroupChatClient(new RecordingCapacitorHttpClient(Respond(HttpStatusCode.OK, "{}")), () => null).GetAsync("g1", default)).Kind)
            .IsEqualTo(GroupChatCallKind.Unknown);

    [Test]
    public async Task The_callers_cancellation_throws() {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(async () => await Build(Throw(new OperationCanceledException(cts.Token))).GetAsync("g1", cts.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task Requests_go_to_the_escaped_routes() {
        var stub = Respond(HttpStatusCode.OK, """{"group_id":"a b"}""");
        var client = Build(stub);

        await client.MakeMainAsync("a b", "p1", default);

        var request = stub.Requests.Single();
        await Assert.That(request.Line).IsEqualTo("POST https://kcap.example/api/group-chats/a%20b/main");
        await Assert.That(request.Body).IsEqualTo("""{"participant_id":"p1"}""");
    }

    [Test]
    public async Task Each_call_uses_its_route_and_verb() {
        var stub = new Stub(request => request.RequestUri!.AbsolutePath.EndsWith("/entries", StringComparison.Ordinal)
            ? Json("""{"entries":[],"next_cursor":null}""")
            : request.Method == HttpMethod.Get
                ? Json(GroupDetail)
                : Json("""{"group_id":"g1"}"""));
        var client = Build(stub);
        var turn = Guid.Parse("33333333-3333-3333-3333-333333333333");

        await client.CreateAsync(Create, default);
        await client.InviteAsync("g1", new InviteGroupChatParticipantRequestDto { Vendor = "codex" }, default);
        await client.PostAsync("g1", Post, default);
        await client.CancelTurnAsync("g1", turn, default);
        await client.AcceptOutputAsync("g1", turn, default);
        await client.RetryAsync("g1", turn, default);
        await client.LeaveAsync("g1", "p2", default);
        await client.CloseAsync("g1", default);
        var detail = await client.GetAsync("g1", default);
        var page = await client.EntriesAsync("g1", "12", 50, default);

        await Assert.That(stub.Requests.Select(r => r.Line)).IsEquivalentTo(new[] {
            "POST https://kcap.example/api/group-chats",
            "POST https://kcap.example/api/group-chats/g1/participants",
            "POST https://kcap.example/api/group-chats/g1/messages",
            "POST https://kcap.example/api/group-chats/g1/turns/33333333-3333-3333-3333-333333333333/cancel",
            "POST https://kcap.example/api/group-chats/g1/turns/33333333-3333-3333-3333-333333333333/accept-output",
            "POST https://kcap.example/api/group-chats/g1/turns/33333333-3333-3333-3333-333333333333/retry",
            "DELETE https://kcap.example/api/group-chats/g1/participants/p2",
            "POST https://kcap.example/api/group-chats/g1/close",
            "GET https://kcap.example/api/group-chats/g1",
            "GET https://kcap.example/api/group-chats/g1/entries?after=12&limit=50",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(detail.Value!.HostSessionId).IsNull();
        await Assert.That(page.Kind).IsEqualTo(GroupChatCallKind.Ok);
        await Assert.That(page.Value!.NextCursor).IsNull();
    }

    const string GroupDetail =
        """{"group_id":"g1","host_session_id":null,"host_cutoff_event_number":null,"state":"open","main_participant_id":"p2","daemon_name":"box","participants":[],"turns":[],"created_at":"2026-01-02T03:04:05+00:00","closed_at":null}""";

    static GroupChatClient Build(Stub stub) => new(new RecordingCapacitorHttpClient(stub), () => Server);

    static Stub Respond(HttpStatusCode status, string body) => new(_ => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    static Stub Throw(Exception ex) => new(_ => throw ex);

    static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        public List<(string Line, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(($"{request.Method} {request.RequestUri!.AbsoluteUri}", body));

            return respond(request);
        }
    }
}
