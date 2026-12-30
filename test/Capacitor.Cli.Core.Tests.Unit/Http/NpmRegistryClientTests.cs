using System.Diagnostics;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

/// <summary>
/// The registered client, driven against a stub registry. <c>Reached</c> is the distinction the
/// caller's backoff rests on: a registry that answered without naming a version has not failed, and
/// arming a backoff for it would suppress the next check for an hour over a well-formed answer.
/// </summary>
public class NpmRegistryClientTests : IDisposable {
    readonly WireMockServer   _server = WireMockServer.Start();
    readonly ServiceProvider  _sp;

    /// The production registration, re-pointed at the stub. AddHttpClient configuration is additive,
    /// so the registry's own 5 s cap and agent name still apply to what these tests drive.
    public NpmRegistryClientTests() =>
        _sp = new ServiceCollection()
            .AddCapacitorForeignClients()
            .AddHttpClient<NpmRegistryClient>(c => c.BaseAddress = new Uri(_server.Url! + "/"))
            .Services.BuildServiceProvider();

    NpmRegistryClient Npm => _sp.GetRequiredService<NpmRegistryClient>();

    public void Dispose() {
        _sp.Dispose();
        _server.Stop();
    }

    void Stub(string channel, int status, string? body = null) {
        var response = Response.Create().WithStatusCode(status);
        if (body is not null) response = response.WithBody(body);

        _server.Given(Request.Create().WithPath($"/@kurrent/kcap/{channel}").UsingGet()).RespondWith(response);
    }

    [Test]
    public async Task A_published_version_is_read_off_the_dist_tag() {
        Stub("latest", 200, """{"version":"1.2.3"}""");

        var result = await Npm.GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(result.Reached).IsTrue();
        await Assert.That(result.Version).IsEqualTo("1.2.3");
    }

    [Test]
    public async Task An_answer_naming_no_version_is_still_an_answer() {
        Stub("latest", 200, """{"dist-tags":{}}""");

        var result = await Npm.GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(result.Reached).IsTrue()
            .Because("a backoff armed here would suppress the next check over a well-formed reply");
        await Assert.That(result.Version).IsNull();
    }

    [Test]
    public async Task A_non_success_status_did_not_reach_the_registry() {
        Stub("latest", 503);

        var result = await Npm.GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(result.Reached).IsFalse();
    }

    [Test]
    public async Task An_unreadable_body_did_not_reach_the_registry() {
        Stub("latest", 200, "not json");

        var result = await Npm.GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(result.Reached).IsFalse();
    }

    /// <summary>The agent name is set at registration now, so nothing on the calling path would
    /// notice it going missing.</summary>
    [Test]
    public async Task The_registered_client_names_itself_to_the_registry() {
        Stub("latest", 200, """{"version":"1.2.3"}""");

        await Npm.GetDistTagAsync("latest", CancellationToken.None);

        var sent = _server.LogEntries.Single().RequestMessage;

        await Assert.That(sent.Headers!["User-Agent"].Single()).IsEqualTo("kcap-cli");
    }

    /// <summary>A registry whose packets are dropped gives up at the connect bound rather than the
    /// request's 5 s cap. The limit sits between the two: how late a loaded host fires the bound's
    /// timer is not what this measures.</summary>
    [Test]
    public async Task A_registry_that_never_answers_gives_up_at_the_connect_bound() {
        using var host = new SilentHost();
        await using var sp   = new ServiceCollection()
            .AddCapacitorForeignClients()
            .AddHttpClient<NpmRegistryClient>(c => c.BaseAddress = new Uri(host.HttpsUrl + "/"))
            .Services.BuildServiceProvider();

        var clock  = Stopwatch.StartNew();
        var result = await sp.GetRequiredService<NpmRegistryClient>().GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(result.Reached).IsFalse();
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(3));
    }

    /// <summary>The profile's <c>hosts.npm_registry</c> is where the registered client reads, a path
    /// under it included.</summary>
    [Test]
    public async Task The_profiles_npm_registry_is_where_the_version_is_read() {
        _server.Given(Request.Create().WithPath("/mirror/@kurrent/kcap/latest").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"version":"7.7.7"}"""));

        var profile = new Profile { Hosts = new HostsSettings { NpmRegistry = _server.Url + "/mirror" } };
        await using var sp = new ServiceCollection()
            .AddSingleton(Resolutions.Of(profile))
            .AddCapacitorForeignClients()
            .BuildServiceProvider();

        var result = await sp.GetRequiredService<NpmRegistryClient>().GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(result.Version).IsEqualTo("7.7.7");
    }

    /// <summary>The registered client sends npm's own token for the URI it actually requests, read from the home's
    /// <c>.npmrc</c>: the profile's https registry gets it, and a client aimed elsewhere after registration does not.
    /// The user-config variables are cleared so the developer's own file cannot answer.</summary>
    [Test, NotInParallel]
    [Arguments(null, "https://npm.example.com/mirror/@kurrent/kcap/latest", "Bearer npm_secret")]
    [Arguments("https://stub.example.com/", "https://stub.example.com/@kurrent/kcap/latest", null)]
    public async Task The_registry_token_in_npmrc_goes_only_with_a_request_to_its_registry(string? repointed, string sentTo, string? authorization) {
        using var lower = EnvScope.Exclusive("npm_config_userconfig", null);
        using var upper = EnvScope.Exclusive("NPM_CONFIG_USERCONFIG", null);
        using var tmp   = new TempDir();
        tmp.CreateFile(".npmrc", "//npm.example.com/mirror/:_authToken=npm_secret\n");

        var registry = new RecordingRegistry();
        var profile  = new Profile { Hosts = new HostsSettings { NpmRegistry = "https://npm.example.com/mirror" } };
        await using var sp = new ServiceCollection()
            .AddSingleton(Resolutions.Of(profile))
            .AddSingleton(new UserHome(tmp.Path))
            .AddCapacitorForeignClients()
            .AddHttpClient<NpmRegistryClient>(c => { if (repointed is not null) c.BaseAddress = new Uri(repointed); })
            .ConfigurePrimaryHttpMessageHandler(() => registry)
            .Services.BuildServiceProvider();

        await sp.GetRequiredService<NpmRegistryClient>().GetDistTagAsync("latest", CancellationToken.None);

        await Assert.That(registry.Sent?.RequestUri?.ToString()).IsEqualTo(sentTo);
        await Assert.That(registry.Sent?.Headers.Authorization?.ToString()).IsEqualTo(authorization);
    }

    sealed class RecordingRegistry : HttpMessageHandler {
        public HttpRequestMessage? Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Sent = request;

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"version":"7.7.7"}""") });
        }
    }
}
