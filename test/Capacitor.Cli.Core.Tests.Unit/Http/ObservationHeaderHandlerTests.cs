using System.Net;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Tests.Unit.Http;

/// <summary>
/// Pins the User-Agent the server maps to a channel: its last token is the surface, and a caller's own
/// agent is never overwritten.
/// </summary>
public class ObservationHeaderHandlerTests {
    sealed class Capture : HttpMessageHandler {
        public HttpRequestMessage? Seen { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Seen = request;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    static async Task<HttpRequestMessage> SendAsync(ClientAgent agent, Action<HttpRequestMessage>? shape = null) {
        var capture = new Capture();
        using var client = new HttpClient(new ObservationHeaderHandler("9.9.12", false, agent) { InnerHandler = capture });
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://kcap.test/x");
        shape?.Invoke(request);

        using var _ = await client.SendAsync(request);

        return capture.Seen!;
    }

    [Test]
    [Arguments(ClientSurface.Cli, "cli")]
    [Arguments(ClientSurface.Desktop, "desktop")]
    [Arguments(ClientSurface.Mcp, "mcp")]
    public async Task Sends_the_surface_as_the_last_agent_token_beside_the_version(ClientSurface surface, string token) {
        var seen = await SendAsync(new ClientAgent(surface));

        var agent = string.Join(" ", seen.Headers.GetValues("User-Agent"));

        await Assert.That(agent).StartsWith($"kcap/{CapacitorVersion.CurrentDisplay()} (");
        await Assert.That(agent).EndsWith($"; {token})");
        await Assert.That(seen.Headers.GetValues(HttpClientExtensions.CliVersionHeader).Single()).IsEqualTo("9.9.12");
    }

    [Test]
    public async Task Keeps_a_user_agent_the_caller_set() {
        var seen = await SendAsync(ClientAgent.Cli, r => r.Headers.TryAddWithoutValidation("User-Agent", "custom/1"));

        await Assert.That(seen.Headers.GetValues("User-Agent").Single()).IsEqualTo("custom/1");
    }
}
