using System.Globalization;
using Capacitor.Cli.Core.WakeUps;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Core.Tests.Unit.WakeUps;

/// The wake-up list route and the read each server answer totalizes to.
public class SessionWakeUpsClientTests {
    const string WakeUpId = "6f1c2a8e-0b1d-4c3e-9a7f-2d5e8b9c0a11";

    sealed class ThrowingHandler(Exception exception) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(exception);
    }

    sealed class CancellingHandler : HttpMessageHandler {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    static WireMockServer Serve(int status, string body) {
        var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/wakeups").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(status).WithBody(body).WithHeader("Content-Type", "application/json"));
        return server;
    }

    static async Task<SessionWakeUpsRead> ReadFrom(WireMockServer server, string sessionId = "s1") {
        using var http = new HttpClient();
        return await new SessionWakeUpsClient(http, server.Urls[0] + "/").ReadAsync(sessionId, CancellationToken.None);
    }

    [Test]
    public async Task A_listing_parses_every_field_and_sends_the_session_id() {
        using var server = Serve(200, $$"""
            {"wakeups":[{"wakeup_id":"{{WakeUpId}}","state":"pending","fire_at":"2026-12-01T13:59:00Z",
              "scheduled_at":"2026-12-01T13:29:00Z","prompt":"Read CI","outcome":null,"settled_at":null}]}
            """);

        var read = await ReadFrom(server, "s 1/x");

        await Assert.That(read.Kind).IsEqualTo(SessionWakeUpsReadKind.Ready);
        var wakeUp = read.WakeUps.Single();
        await Assert.That(wakeUp.WakeUpId).IsEqualTo(Guid.Parse(WakeUpId));
        await Assert.That(wakeUp.State).IsEqualTo("pending");
        await Assert.That(wakeUp.FireAt).IsEqualTo(DateTimeOffset.Parse("2026-12-01T13:59:00Z", CultureInfo.InvariantCulture));
        await Assert.That(wakeUp.ScheduledAt).IsEqualTo(DateTimeOffset.Parse("2026-12-01T13:29:00Z", CultureInfo.InvariantCulture));
        await Assert.That(wakeUp.Prompt).IsEqualTo("Read CI");
        await Assert.That(wakeUp.Outcome).IsNull();
        await Assert.That(wakeUp.SettledAt).IsNull();
        await Assert.That(server.LogEntries.Single().RequestMessage.Query!["session_id"].Single()).IsEqualTo("s 1/x");
    }

    [Test]
    public async Task Unauthorized_reads_as_signed_out() {
        using var server = Serve(401, "");

        await Assert.That((await ReadFrom(server)).Kind).IsEqualTo(SessionWakeUpsReadKind.SignedOut);
    }

    [Test]
    public async Task A_coded_refusal_reads_as_refused() {
        using var server = Serve(403, """{"error":"session_not_owned","message":"You do not own this session."}""");

        await Assert.That((await ReadFrom(server)).Kind).IsEqualTo(SessionWakeUpsReadKind.Refused);
    }

    /// With the feature off nothing is mapped under the route, so the answer carries no refusal code.
    [Test]
    [Arguments(404)]
    [Arguments(405)]
    public async Task An_uncoded_404_or_405_reads_as_unsupported(int status) {
        using var server = Serve(status, "");

        await Assert.That((await ReadFrom(server)).Kind).IsEqualTo(SessionWakeUpsReadKind.Unsupported);
    }

    [Test]
    [Arguments(500, """{"error":"boom"}""")]
    [Arguments(200, "not json")]
    [Arguments(200, """{"wakeups":null}""")]
    [Arguments(200, """{"wakeups":[null]}""")]
    public async Task A_server_error_or_unreadable_body_reads_as_unreachable(int status, string body) {
        using var server = Serve(status, body);

        var read = await ReadFrom(server);

        await Assert.That(read.Kind).IsEqualTo(SessionWakeUpsReadKind.Unreachable);
        await Assert.That(read.WakeUps.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_transient_failure_reads_as_unreachable() {
        using var http = new HttpClient(new ThrowingHandler(new HttpRequestException("connection refused")));

        var read = await new SessionWakeUpsClient(http, "http://localhost:1").ReadAsync("s1", CancellationToken.None);

        await Assert.That(read.Kind).IsEqualTo(SessionWakeUpsReadKind.Unreachable);
    }

    [Test]
    public async Task The_callers_cancellation_propagates() {
        using var http = new HttpClient(new CancellingHandler());
        using var cts = new CancellationTokenSource();
        var pending = new SessionWakeUpsClient(http, "http://localhost:1").ReadAsync("s1", cts.Token);

        await cts.CancelAsync();

        await Assert.That(async () => await pending).Throws<OperationCanceledException>();
    }
}
