using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Client.Tests.Unit;

public class ServerSessionByIdTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static void Answer(WireMockServer server, string items) =>
        server.Given(Request.Create().WithPath("/api/sessions/listing").UsingGet().WithParam("session_id", "s1").WithParam("limit", "1"))
              .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                  .WithBody($$"""{"items":[{{items}}],"total":0,"limit":1,"offset":0}"""));

    static string Row(string id) =>
        $$$"""{"session_id":"{{{id}}}","status":"ended","started_at":"2026-10-22T13:04:24Z","last_activity_at":"2026-10-22T16:56:41Z","recording":{"machine_id":"mach-1","config_dir":"/home/me/.claude"}}""";

    [Test]
    public async Task The_session_comes_back_with_its_recording() {
        using var server = WireMockServer.Start();
        Answer(server, Row("s1"));
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;

        var read = await ServerSessionsService.HttpSession(http, profiles)("s1", CancellationToken.None);

        await Assert.That(read.Outcome).IsEqualTo(ServerReadOutcome.Ok);
        await Assert.That(read.Row!.Recording!.MachineId).IsEqualTo("mach-1");
    }

    [Test]
    public async Task No_row_is_a_session_the_viewer_cannot_see() {
        using var server = WireMockServer.Start();
        Answer(server, "");
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;

        var read = await ServerSessionsService.HttpSession(http, profiles)("s1", CancellationToken.None);

        await Assert.That(read).IsEqualTo(new SessionRowFetch(ServerReadOutcome.Ok, null));
    }

    /// <summary>A server that predates the filter ignores it and answers its newest session.</summary>
    [Test]
    public async Task Another_sessions_row_is_a_server_that_cannot_read_by_id() {
        using var server = WireMockServer.Start();
        Answer(server, Row("s-newest"));
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;

        var read = await ServerSessionsService.HttpSession(http, profiles)("s1", CancellationToken.None);

        await Assert.That(read).IsEqualTo(new SessionRowFetch(ServerReadOutcome.Unavailable, null));
    }
}
