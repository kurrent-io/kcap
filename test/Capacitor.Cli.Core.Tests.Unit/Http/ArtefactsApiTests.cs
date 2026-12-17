using System.Net;
using Capacitor.Cli.Core.Http;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

/// <summary>
/// <see cref="ArtefactsApi"/> driven against a stub server. What is under test is the status
/// mapping, because that is where the client can quietly lose information the server went out of
/// its way to keep: a 403 and a 404 mean different things (visible-but-not-yours vs. no such
/// artefact), and a refusal carries the ceiling it hit.
/// </summary>
public class ArtefactsApiTests : IDisposable {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();

    string Url => _server.Urls[0];

    public void Dispose() => _server.Stop();

    ArtefactsApi Api() {
        var profiles = Resolutions.At(Url, Config.Root);

        return new ArtefactsApi(new FixedCapacitorHttpClient(), new CapacitorServer(Url, Config.Root, profiles), TimeProvider.System);
    }

    static PublishArtefactBody Body() => new("Plan", "<p>x</p>", null, null);

    const string DetailJson = """
        {
          "artefact": {
            "artefact_id": "a1",
            "title": "Plan",
            "owner_user_id": "github:7",
            "visibility": "see shared_with",
            "latest_version": 2,
            "updated_at": "2026-09-16T10:00:00+00:00",
            "is_owner": true,
            "url": "https://kcap.test/artefacts/a1",
            "object_key": "page:a1",
            "shared_with": [{
              "audience": { "key": "team:platform", "name": "Platform", "kind": "team", "detail": null, "avatar_url": null, "inactive": false },
              "relation": { "relation": "viewer", "label": "Can view" }
            }]
          },
          "grants": [],
          "notice": null
        }
        """;

    const string ListJson = """
        {
          "artefacts": [{
            "artefact_id": "a1",
            "title": "Plan",
            "owner_user_id": "github:7",
            "visibility": "org",
            "latest_version": 2,
            "updated_at": "2026-09-16T10:00:00+00:00",
            "is_owner": true,
            "url": "https://kcap.test/artefacts/a1"
          }]
        }
        """;

    /// <summary>A publish sends its kind and work items in the server's snake_case, and binds the references it did not link.</summary>
    [Test]
    public async Task A_publish_sends_its_kind_and_work_items_and_reads_back_those_not_linked() {
        _server.Given(Request.Create().WithPath("/api/artefacts").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Created)
                                    .WithHeader("Content-Type", "application/json")
                                    .WithBody(DetailJson.Replace("\"notice\": null", "\"notice\": null, \"work_items_not_linked\": [\"PROJ-9\"]")));

        var result = await Api().PublishAsync(new PublishArtefactBody("Plan", "<p>x</p>", null, null, "adr", ["PROJ-1", "PROJ-9"]));

        var sent = System.Text.Json.Nodes.JsonNode.Parse(_server.LogEntries[^1].RequestMessage.Body!)!;
        await Assert.That(sent["kind"]!.GetValue<string>()).IsEqualTo("adr");
        await Assert.That(sent["work_items"]!.AsArray().Select(n => n!.GetValue<string>())).IsEquivalentTo(["PROJ-1", "PROJ-9"]);

        var written = await Assert.That(result).IsTypeOf<ArtefactWriteResult.Written>();
        await Assert.That(written!.Detail.WorkItemsNotLinked).IsEquivalentTo(["PROJ-9"]);
    }

    [Test]
    public async Task A_created_artefact_comes_back_whole() {
        _server.Given(Request.Create().WithPath("/api/artefacts").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Created)
                                    .WithHeader("Content-Type", "application/json").WithBody(DetailJson));

        var result = await Api().PublishAsync(Body());

        var written = await Assert.That(result).IsTypeOf<ArtefactWriteResult.Written>();

        // snake_case is the server's global policy — binding it with web defaults would leave every
        // one of these silently at its default.
        await Assert.That(written!.Detail.Artefact.ArtefactId).IsEqualTo("a1");
        await Assert.That(written.Detail.Artefact.LatestVersion).IsEqualTo(2);
        await Assert.That(written.Detail.Artefact.IsOwner).IsTrue();
        await Assert.That(written.Detail.Artefact.Url).IsEqualTo("https://kcap.test/artefacts/a1");
        await Assert.That(written.Detail.Artefact.ObjectKey).IsEqualTo("page:a1");
        await Assert.That(written.Detail.Artefact.SharedWith!.Single().Audience.Key).IsEqualTo("team:platform");
        await Assert.That(written.Detail.Artefact.SharedWith!.Single().Relation.Relation).IsEqualTo("viewer");
    }

    [Test]
    public async Task A_refusal_carries_the_limit_it_hit() {
        _server.Given(Request.Create().WithPath("/api/artefacts").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.BadRequest)
                                    .WithHeader("Content-Type", "application/json")
                                    .WithBody("""{"code":"content_too_large","message":"Too big.","limit":4194304}"""));

        var refused = await Assert.That(await Api().PublishAsync(Body())).IsTypeOf<ArtefactWriteResult.Refused>();

        await Assert.That(refused!.Error.Code).IsEqualTo("content_too_large");
        await Assert.That(refused.Error.Limit).IsEqualTo(4194304L);
    }

    [Test]
    public async Task Forbidden_and_not_found_stay_apart() {
        // The server answers 404 when the caller could not have seen the artefact at all and 403
        // when they can see it but do not own it. Collapsing them here would throw away the only
        // signal that tells someone which of the two happened.
        _server.Given(Request.Create().WithPath("/api/artefacts/a1/versions").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.Forbidden));

        _server.Given(Request.Create().WithPath("/api/artefacts/gone/versions").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.NotFound));

        await Assert.That(await Api().PublishVersionAsync("a1", "<p>x</p>", null)).IsTypeOf<ArtefactWriteResult.NotYours>();
        await Assert.That(await Api().PublishVersionAsync("gone", "<p>x</p>", null)).IsTypeOf<ArtefactWriteResult.NotFound>();
    }

    [Test]
    public async Task A_delete_answers_no_content() {
        _server.Given(Request.Create().WithPath("/api/artefacts/a1").UsingDelete())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.NoContent));

        await Assert.That(await Api().DeleteAsync("a1")).IsTypeOf<ArtefactWriteResult.Gone>();
    }

    [Test]
    public async Task An_id_is_escaped_into_its_own_path_segment() {
        // The stub matches the DECODED path, so this passing is what proves the id was escaped into
        // one segment on the wire rather than left to split the route.
        _server.Given(Request.Create().WithPath("/api/artefacts/a b/versions").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json").WithBody(DetailJson));

        await Assert.That(await Api().PublishVersionAsync("a b", "<p>x</p>", null)).IsTypeOf<ArtefactWriteResult.Written>();
    }

    /// <summary>An absent description must not reach the server as an empty one, which would clear the page's.</summary>
    [Test]
    [Arguments("Final", "Final")]
    [Arguments(null, null)]
    public async Task A_version_sends_the_description_it_was_given(string? description, string? sent) {
        _server.Given(Request.Create().WithPath("/api/artefacts/a1/versions").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json").WithBody(DetailJson));

        await Api().PublishVersionAsync("a1", "<p>x</p>", null, description: description);

        var body = System.Text.Json.Nodes.JsonNode.Parse(_server.LogEntries.Single().RequestMessage.Body!)!;

        await Assert.That(body["description"]?.GetValue<string>()).IsEqualTo(sent);
    }

    [Test]
    public async Task A_listing_binds_its_snake_case_envelope() {
        _server.Given(Request.Create().WithPath("/api/artefacts").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json")
                                    .WithBody(ListJson));

        var listed = await Api().ListAsync();

        await Assert.That(listed.Count).IsEqualTo(1);
        await Assert.That(listed[0].ArtefactId).IsEqualTo("a1");
        await Assert.That(listed[0].IsOwner).IsTrue();
    }

    /// <summary>A server that predates sharing sends neither field, which is how a caller tells it cannot share from kcap.</summary>
    [Test]
    public async Task A_listing_from_a_server_without_sharing_has_no_object_key() {
        _server.Given(Request.Create().WithPath("/api/artefacts").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json")
                                    .WithBody(ListJson));

        var page = (await Api().ListAsync()).Single();

        await Assert.That(page.ObjectKey).IsNull();
        await Assert.That(page.SharedWith).IsNull();
        await Assert.That(page.Visibility).IsEqualTo("org");
    }

    [Test]
    public async Task A_read_serves_the_version_its_record_names() {
        // Without a pin, a version published between the two requests would be served as the older one.
        _server.Given(Request.Create().WithPath("/api/artefacts/a1").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json").WithBody(DetailJson));

        _server.Given(Request.Create().WithPath("/artefacts/a1/content").WithParam("v", "2").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("<p>v2</p>"));

        var read = await Assert.That(await Api().ReadAsync("a1", null)).IsTypeOf<ArtefactReadResult.Read>();

        await Assert.That(read!.Version).IsEqualTo(2);
        await Assert.That(read.Html).IsEqualTo("<p>v2</p>");
        await Assert.That(read.Artefact.Title).IsEqualTo("Plan");
    }

    [Test]
    public async Task A_read_of_a_named_version_asks_for_that_version() {
        _server.Given(Request.Create().WithPath("/api/artefacts/a1").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json").WithBody(DetailJson));

        _server.Given(Request.Create().WithPath("/artefacts/a1/content").WithParam("v", "1").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK).WithBody("<p>v1</p>"));

        var read = await Assert.That(await Api().ReadAsync("a1", 1)).IsTypeOf<ArtefactReadResult.Read>();

        await Assert.That(read!.Html).IsEqualTo("<p>v1</p>");
    }

    [Test]
    public async Task A_page_the_profile_may_not_open_reads_as_not_found_without_asking_for_its_content() {
        _server.Given(Request.Create().WithPath("/api/artefacts/hidden").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.NotFound));

        await Assert.That(await Api().ReadAsync("hidden", null)).IsTypeOf<ArtefactReadResult.NotFound>();
        await Assert.That(_server.LogEntries.Any(e => e.RequestMessage.Path.EndsWith("/content", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task An_unexpected_status_is_an_exception_rather_than_a_silent_value() {
        _server.Given(Request.Create().WithPath("/api/artefacts").UsingPost())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.InternalServerError).WithBody("boom"));

        await Assert.That(async () => await Api().PublishAsync(Body())).Throws<CapacitorApiException>();
    }

    const string HitJson = """
        {
          "artefact_id": "a1",
          "title": "Ferry timetable",
          "owner_user_id": "github:42",
          "owner_display_name": "Ada Lovelace",
          "visibility": "org",
          "latest_version": 3,
          "updated_at": "2026-09-16T10:00:00+00:00",
          "is_owner": true,
          "url": "https://kcap.test/pages/a1",
          "excerpt": "harbour departures",
          "matched_in": "body",
          "object_key": "page:a1"
        }
        """;

    void AnswerSearch(string body) =>
        _server.Given(Request.Create().WithPath("/api/search").UsingGet())
               .RespondWith(Response.Create().WithStatusCode(HttpStatusCode.OK)
                                    .WithHeader("Content-Type", "application/json").WithBody(body));

    /// <summary>An older server answers <c>mode=pages</c> as a session search, with no pages lane;
    /// reading that as "nothing matched" would hide that the server cannot search pages at all.</summary>
    [Test]
    [Arguments("""{"sessions":[],"transcripts":null,"took_ms":1}""")]
    [Arguments("""{"sessions":null,"transcripts":null,"took_ms":1,"pages":null}""")]
    public async Task Search_tells_an_older_server_from_an_empty_answer(string body) {
        AnswerSearch(body);

        await Assert.That(await Api().SearchAsync("ferry", 20)).IsTypeOf<ArtefactSearchResult.ServerTooOld>();
    }

    [Test]
    public async Task Search_with_an_empty_pages_lane_found_nothing() {
        AnswerSearch("""{"sessions":null,"transcripts":null,"took_ms":0,"pages":[]}""");

        var found = await Assert.That(await Api().SearchAsync("ferry", 20)).IsTypeOf<ArtefactSearchResult.Found>();

        await Assert.That(found!.Pages).IsEmpty();
    }

    [Test]
    public async Task Search_binds_every_hit_field_and_escapes_the_query() {
        AnswerSearch($$"""{"sessions":null,"transcripts":null,"took_ms":3,"pages":[{{HitJson}}]}""");

        var found = await Assert.That(await Api().SearchAsync("ferry & timetable#", 7)).IsTypeOf<ArtefactSearchResult.Found>();

        var hit = found!.Pages.Single();
        await Assert.That(hit.ArtefactId).IsEqualTo("a1");
        await Assert.That(hit.Title).IsEqualTo("Ferry timetable");
        await Assert.That(hit.OwnerUserId).IsEqualTo("github:42");
        await Assert.That(hit.OwnerDisplayName).IsEqualTo("Ada Lovelace");
        await Assert.That(hit.Visibility).IsEqualTo("org");
        await Assert.That(hit.LatestVersion).IsEqualTo(3);
        await Assert.That(hit.UpdatedAt).IsEqualTo(new DateTimeOffset(2026, 9, 16, 10, 0, 0, TimeSpan.Zero));
        await Assert.That(hit.IsOwner).IsTrue();
        await Assert.That(hit.Url).IsEqualTo("https://kcap.test/pages/a1");
        await Assert.That(hit.Excerpt).IsEqualTo("harbour departures");
        await Assert.That(hit.MatchedIn).IsEqualTo("body");
        await Assert.That(hit.ObjectKey).IsEqualTo("page:a1");

        var request = _server.LogEntries.Single().RequestMessage;
        await Assert.That(request.Query!["q"].Single()).IsEqualTo("ferry & timetable#");
        await Assert.That(request.Query["mode"].Single()).IsEqualTo("pages");
        await Assert.That(request.Query["limit"].Single()).IsEqualTo("7");
    }
}
