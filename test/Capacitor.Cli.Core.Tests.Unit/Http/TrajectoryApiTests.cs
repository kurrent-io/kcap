using System.Net;
using System.Text.Json;
using Capacitor.Cli.Core.Http;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

public class TrajectoryApiTests : IDisposable {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    readonly WireMockServer _server = WireMockServer.Start();
    public void Dispose() => _server.Stop();

    TrajectoryApi Api() => new(new FixedCapacitorHttpClient(),
        new CapacitorServer(_server.Urls[0], Config.Root, Resolutions.At(_server.Urls[0], Config.Root)), TimeProvider.System);

    [Test]
    public async Task Pagination_uses_count_cursor_and_stops_at_initial_tail() {
        Page("0", """{"last_event_number":102,"next_from":2,"events":[{"event_number":100},{"event_number":101}]}""");
        Page("2", """{"last_event_number":104,"next_from":4,"events":[{"event_number":102},{"event_number":103}]}""");
        var events = await Api().GetEventsAsync("s");
        await Assert.That(events.Count).IsEqualTo(3);
        await Assert.That(events[2]!["event_number"]!.GetValue<int>()).IsEqualTo(102);
    }

    [Test]
    public async Task Stream_that_skips_past_its_advertised_tail_is_rejected_not_returned_partial() {
        Page("0", """{"last_event_number":102,"next_from":2,"events":[{"event_number":100},{"event_number":101}]}""");
        Page("2", """{"last_event_number":104,"next_from":4,"events":[{"event_number":103},{"event_number":104}]}""");
        await Assert.That(async () => await Api().GetEventsAsync("s")).Throws<JsonException>();
    }

    [Test]
    public async Task Nonadvancing_cursor_is_rejected() {
        Page("0", """{"last_event_number":10,"next_from":0,"events":[{"event_number":0}]}""");
        await Assert.That(async () => await Api().GetEventsAsync("s")).Throws<JsonException>();
    }

    [Test]
    public async Task Truncated_page_without_cursor_is_rejected() {
        Page("0", """{"last_event_number":10,"events":[{"event_number":0}]}""");
        await Assert.That(async () => await Api().GetEventsAsync("s")).Throws<JsonException>();
    }

    [Test]
    public async Task Hidden_or_missing_session_says_not_found_without_the_api_path() {
        _server.Given(Request.Create().WithPath("/api/sessions/s/events").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.NotFound));
        var failure = await Assert.That(async () => await Api().GetEventsAsync("s")).Throws<CapacitorApiException>();
        await Assert.That(failure!.Status).IsEqualTo(404);
        await Assert.That(failure.Message).Contains("Session not found: s");
        await Assert.That(failure.Message).DoesNotContain("/api/");
    }

    [Test]
    public async Task Missing_summary_says_not_found_instead_of_naming_the_route() {
        _server.Given(Request.Create().WithPath("/api/sessions/s/summary").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.NotFound));
        var failure = await Assert.That(async () => await Api().GetSessionAsync("s")).Throws<CapacitorApiException>();
        await Assert.That(failure!.Message).Contains("Session not found: s");
        await Assert.That(failure.Message).DoesNotContain("/api/");
    }

    [Test]
    public async Task Missing_child_stream_is_not_reported_as_a_missing_session() {
        _server.Given(Request.Create().WithPath("/api/sessions/s/agents/child/events").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.NotFound));
        var failure = await Assert.That(async () => await Api().GetEventsAsync("s", "child")).Throws<CapacitorApiException>();
        await Assert.That(failure!.Message).Contains("Subagent not found in session s: child.");
    }

    [Test]
    public async Task Not_found_message_keeps_a_recorded_agent_id_out_of_the_terminal() {
        var failure = await Assert.That(async () => await Api().GetEventsAsync("s", "child\u001b[2J")).Throws<CapacitorApiException>();
        await Assert.That(failure!.Status).IsEqualTo(404);
        await Assert.That(failure.Message).DoesNotContain("\u001b");
        await Assert.That(failure.Message).Contains("Subagent not found in session s: child[2J.");
    }

    [Test]
    public async Task Child_is_read_through_the_session_agent_events_route() {
        _server.Given(Request.Create().WithPath("/api/sessions/s/agents/child/events").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"last_event_number":0,"next_from":null,"events":[{"event_number":0}]}"""));
        var events = await Api().GetEventsAsync("s", "child");
        await Assert.That(events.Count).IsEqualTo(1);
    }

    void Page(string from, string body) => _server.Given(Request.Create().WithPath("/api/sessions/s/events").WithParam("from", from).UsingGet())
        .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(body));
}
