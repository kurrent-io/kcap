using Capacitor.App.Services;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.App.Tests.Unit.Services;

public class ServerLaunchFailureHttpTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    /// <summary>The details carry the engine's own output and reach the clipboard and a support report, so a
    /// credential in them is redacted before they are offered.</summary>
    [Test]
    public async Task The_owner_reads_the_details_with_credentials_redacted() {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/agents/a1/launch-failure").UsingGet())
              .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                  .WithBody("""{"details":"engine log line\nAuthorization: Bearer test-secret-value"}"""));
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;

        var details = await ServerLaunchFailureHttp.Details(http, profiles)("a1", CancellationToken.None);

        await Assert.That(details).IsEqualTo("engine log line\nAuthorization: [REDACTED]");
    }

    [Test]
    [Arguments(404)]
    [Arguments(403)]
    [Arguments(401)]
    [Arguments(500)]
    public async Task Any_refusal_or_failure_reads_as_no_details(int status) {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/agents/a1/launch-failure").UsingGet())
              .RespondWith(Response.Create().WithStatusCode(status));
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;

        await Assert.That(await ServerLaunchFailureHttp.Details(http, profiles)("a1", CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task An_unreachable_server_reads_as_no_details() {
        using var server = WireMockServer.Start();
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;
        server.Stop();

        await Assert.That(await ServerLaunchFailureHttp.Details(http, profiles)("a1", CancellationToken.None)).IsNull();
    }
}
