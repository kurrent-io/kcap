using Capacitor.Cli.Ide;
using Capacitor.Client;

namespace Capacitor.Cli.Tests.Unit.Ide;

public class ConnectionMappingTests {
    static ServerConnection Server(string? url, ServerLaneStatus? lane = null) =>
        ConnectionMapping.From(new AttachStatus(AttachState.Connected, null, null), "dev-laptop", lane ?? new(ServerLaneState.Dormant), url).Server;

    /// <summary>The URL goes out in the form kcap compares servers by, so two spellings of one server are one.</summary>
    [Test]
    [Arguments("https://kcap.example.com", "https://kcap.example.com:443")]
    [Arguments("https://KCAP.example.com:443/", "https://kcap.example.com:443")]
    [Arguments("http://localhost:5108/base/", "http://localhost:5108/base")]
    public async Task The_server_url_is_canonical(string configured, string sent) =>
        await Assert.That(Server(configured).Url).IsEqualTo(sent);

    /// <summary>A URL carrying credentials or a query is not a server base, and is never repeated to the client.</summary>
    [Test]
    [Arguments("https://user:secret@kcap.example.com")]
    [Arguments("https://kcap.example.com/?token=secret")]
    [Arguments("")]
    [Arguments(null)]
    public async Task A_url_that_is_no_server_base_is_absent(string? configured) =>
        await Assert.That(Server(configured).Url).IsNull();
}
