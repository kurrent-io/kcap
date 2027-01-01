using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.App.Tests.Unit.Services;

/// Unauthorized means the sign-in was refused: a refresh that got no answer must read as a failed call instead.
public class UnansweredRefreshTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    public enum ServerCall { Agents, Listing, Session, Summary, Events, Upload }

    [Test]
    [MatrixDataSource]
    public async Task Only_a_refused_refresh_reads_as_signed_out(
            [Matrix(ServerCall.Agents, ServerCall.Listing, ServerCall.Session, ServerCall.Summary, ServerCall.Events, ServerCall.Upload)] ServerCall call,
            [Matrix(503, 401)] int refreshAnswer) {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/auth/refresh").UsingPost()).RespondWith(Response.Create().WithStatusCode(refreshAnswer));
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;
        await AuthFixtures.NewTokenStore(Config.Root).SaveAsync(profiles.Name, new StoredTokens {
            AccessToken = "expired", ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1), GitHubUsername = "alice",
            Provider = AuthProvider.GitHubApp, ServerUrl = server.Url!,
        });

        await Assert.That(await UnauthorizedAsync(call, http, profiles)).IsEqualTo(refreshAnswer == 401);
        await Assert.That(server.LogEntries.Any(e => e.RequestMessage!.Path == "/auth/refresh")).IsTrue();
    }

    /// The token looked valid when the call began and the server refused it. An upload is left out: its body cannot be
    /// sent twice, so no refresh is tried.
    [Test]
    [MatrixDataSource]
    public async Task A_refused_call_reads_as_signed_out_only_once_the_refresh_is_refused_too(
            [Matrix(ServerCall.Agents, ServerCall.Listing, ServerCall.Session, ServerCall.Summary, ServerCall.Events)] ServerCall call,
            [Matrix(503, 401)] int refreshAnswer) {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/*")).RespondWith(Response.Create().WithStatusCode(401));
        server.Given(Request.Create().WithPath("/auth/refresh").UsingPost()).RespondWith(Response.Create().WithStatusCode(refreshAnswer));
        var (http, profiles, provider) = await WireMockLane.BuildAsync(server, Config.Root);
        await using var _ = provider;

        await Assert.That(await UnauthorizedAsync(call, http, profiles)).IsEqualTo(refreshAnswer == 401);
        await Assert.That(server.LogEntries.Any(e => e.RequestMessage!.Path == "/auth/refresh")).IsTrue();
    }

    static async Task<bool> UnauthorizedAsync(ServerCall call, ICapacitorHttpClient http, ProfileContext profiles) {
        var ct = CancellationToken.None;
        return call switch {
            ServerCall.Agents  => (await RemoteAgentsService.HttpFetch(http, profiles)(ct)).Unauthorized,
            ServerCall.Listing => (await ServerSessionsService.HttpFetch(http, profiles)(new("active", null, 100, 0), ct)).Unauthorized,
            ServerCall.Session => (await ServerSessionsService.HttpSession(http, profiles)("s1", ct)).Outcome == ServerReadOutcome.Unauthorized,
            ServerCall.Summary => (await ServerSearchHttp.Summary(http, profiles)("s1", ct)).Outcome == ServerReadOutcome.Unauthorized,
            ServerCall.Events  => (await ServerSessionHttp.SessionEventsReader(http, profiles)("s1", 0, null, null, ct)).Unauthorized,
            _            => (await new ServerAttachmentUploader(http, profiles).UploadAsync([], ct)).Kind == UploadKind.Unauthorized,
        };
    }
}
