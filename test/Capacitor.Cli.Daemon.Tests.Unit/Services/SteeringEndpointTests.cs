using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The steering socket over real Unix-domain connections: who can reach it, what it answers, and that no
/// client can wedge or fault it.</summary>
[ExcludeOn(OS.Windows)] // steering isn't offered on Windows
[UnsupportedOSPlatform("windows")]
public class SteeringEndpointTests {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    const string Name = "t";

    const UnixFileMode GroupOrOther =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    static readonly byte[] WellFormed = Ascii(
        "POST /attach HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");

    CapturingLogger Log { get; } = new();

    string SocketPath => Daemons.Store.SteeringSocketPath(Name);

    SteeringEndpoint Endpoint(
            TimeSpan? deadline = null, int maxConnections = 16,
            IReadOnlyDictionary<string, Func<SteeringHttpRequest, CancellationToken, Task<SteeringHttpResponse>>>? routes = null) =>
        new(SocketPath, routes ?? TestSteering.NoRoutes, TimeProvider.System, Log) {
            MaxHeaderBytes  = 1024,
            MaxBodyBytes    = 4096,
            RequestDeadline = deadline ?? TimeSpan.FromSeconds(10),
            MaxConnections  = maxConnections,
        };

    [Test]
    public async Task The_socket_is_owner_only() {
        var stateDir = Daemons.CreateDir(Name);
        File.SetUnixFileMode(stateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                     | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                     | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        await using var endpoint = Endpoint();

        await Assert.That(endpoint.TryBind(out var failure)).IsTrue();
        await Assert.That(failure).IsNull();
        await Assert.That(File.GetUnixFileMode(SocketPath) & GroupOrOther).IsEqualTo(UnixFileMode.None);
        await Assert.That(File.GetUnixFileMode(stateDir) & GroupOrOther).IsEqualTo(UnixFileMode.None);
    }

    [Test]
    public async Task The_socket_comes_and_goes_without_a_restart() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var endpoint = Endpoint();

        endpoint.TryBind(out _);
        await Assert.That(StatusOf(await RequestAsync(WellFormed, cts.Token))).IsEqualTo("404");

        await endpoint.UnbindAsync();
        await Assert.That(File.Exists(SocketPath)).IsFalse();
        await Assert.That(async () => await RequestAsync(WellFormed, cts.Token)).Throws<SocketException>();

        await Assert.That(endpoint.TryBind(out _)).IsTrue();
        await Assert.That(StatusOf(await RequestAsync(WellFormed, cts.Token))).IsEqualTo("404");
    }

    /// <summary>Each attack is refused with a status or dropped, a well-formed request is served while it is held and
    /// after it is gone, and nothing reaches the endpoint's own fault log.</summary>
    [Test]
    [Arguments("garbage")]
    [Arguments("oversized_header_block")]
    [Arguments("oversized_content_length")]
    [Arguments("overflowing_content_length")]
    [Arguments("malformed_content_length")]
    [Arguments("lying_content_length")]
    [Arguments("slow_client")]
    [Arguments("abrupt_close")]
    public async Task A_malformed_request_is_refused_without_harming_the_daemon(string attack) {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var endpoint = Endpoint(deadline: TimeSpan.FromSeconds(1));
        endpoint.TryBind(out _);

        (byte[] Bytes, bool Close, string? Status) bad = attack switch {
            "garbage"                    => (Garbage(), false, "400"),
            "oversized_header_block"     => (Ascii($"POST /attach HTTP/1.1\r\nX-Pad: {new string('a', 2048)}\r\n\r\n"), false, "431"),
            "oversized_content_length"   => (Ascii("POST /attach HTTP/1.1\r\nContent-Length: 4097\r\n\r\n"), false, "413"),
            "overflowing_content_length" => (Ascii("POST /attach HTTP/1.1\r\nContent-Length: 99999999999999999999\r\n\r\n"), false, "413"),
            "malformed_content_length"   => (Ascii("POST /attach HTTP/1.1\r\nContent-Length: 2, 2\r\n\r\n{}"), false, "400"),
            "lying_content_length"       => (Ascii("POST /attach HTTP/1.1\r\nContent-Length: 100\r\n\r\n{}"), false, null),
            "slow_client"                => (Ascii("POST /attach HTTP/1.1\r\nHost: loc"), false, null),
            "abrupt_close"               => (Ascii("POST /attach HTTP/1.1\r\nContent-Length: 10\r\n\r\n{\"a\""), true, null),
            _                            => throw new ArgumentOutOfRangeException(nameof(attack)),
        };

        using var attacker = await ConnectAsync(cts.Token);
        await SendAsync(attacker, bad.Bytes, cts.Token);
        if (bad.Close) attacker.Close();

        await Assert.That(StatusOf(await RequestAsync(WellFormed, cts.Token))).IsEqualTo("404");

        if (!bad.Close) await Assert.That(StatusOf(await ReadToEndAsync(attacker, cts.Token))).IsEqualTo(bad.Status);

        await Assert.That(StatusOf(await RequestAsync(WellFormed, cts.Token))).IsEqualTo("404");
        await Assert.That(endpoint.IsBound).IsTrue();
        await Assert.That(Log.Warnings).IsEmpty();
    }

    /// <summary>Busy is said rather than left to look like a daemon that died mid-request.</summary>
    [Test]
    public async Task Connections_past_the_cap_are_told_the_endpoint_is_busy_until_one_frees() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var endpoint = Endpoint(maxConnections: 2);
        endpoint.TryBind(out _);

        var first  = await ConnectAsync(cts.Token);
        var second = await ConnectAsync(cts.Token);

        // The listen backlog is as deep as the cap, so a connect is refused until the endpoint has taken those two off it.
        string busy;
        while (true) {
            try {
                busy = await RequestAsync(WellFormed, cts.Token);
                break;
            } catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) {
                await Task.Delay(20, cts.Token);
            }
        }

        await Assert.That(StatusOf(busy)).IsEqualTo("503");
        await Assert.That(busy).Contains("Connection: close\r\n");
        await Assert.That(busy).EndsWith("{\"error\":\"busy\"}");

        first.Dispose();
        second.Dispose();

        // A slot frees once the endpoint reads the close, which it does on its own schedule.
        string? status;
        while ((status = StatusOf(await RequestAsync(WellFormed, cts.Token))) == "503") await Task.Delay(20, cts.Token);
        await Assert.That(status).IsEqualTo("404");
    }

    [Test]
    public async Task A_bind_after_the_socket_file_has_gone_binds_it_again() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var endpoint = Endpoint();
        endpoint.TryBind(out _);

        File.Delete(SocketPath);

        await Assert.That(endpoint.TryBind(out var failure)).IsTrue();
        await Assert.That(failure).IsNull();
        await Assert.That(StatusOf(await RequestAsync(WellFormed, cts.Token))).IsEqualTo("404");
        await Assert.That(File.GetUnixFileMode(SocketPath) & GroupOrOther).IsEqualTo(UnixFileMode.None);

        await endpoint.UnbindAsync();
        await Assert.That(File.Exists(SocketPath)).IsFalse();
    }

    /// <summary>The shape a route gets and gives back: a POST's body in, JSON out, on a connection that closes.</summary>
    [Test]
    public async Task A_route_answers_its_post_and_nothing_else() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var routes = new Dictionary<string, Func<SteeringHttpRequest, CancellationToken, Task<SteeringHttpResponse>>> {
            ["/echo"] = (request, _) => Task.FromResult(new SteeringHttpResponse(200, request.Body)),
            ["/boom"] = (_, _) => throw new InvalidOperationException("route fault"),
        };
        await using var endpoint = Endpoint(routes: routes);
        endpoint.TryBind(out _);

        var echoed = await RequestAsync(Ascii("POST /echo HTTP/1.1\r\ncontent-length: 7\r\n\r\n{\"a\":1}"), cts.Token);

        await Assert.That(StatusOf(echoed)).IsEqualTo("200");
        await Assert.That(echoed).Contains("Content-Type: application/json\r\n");
        await Assert.That(echoed).Contains("Content-Length: 7\r\n");
        await Assert.That(echoed).Contains("Connection: close\r\n");
        await Assert.That(echoed).EndsWith("\r\n\r\n{\"a\":1}");

        await Assert.That(StatusOf(await RequestAsync(Ascii("GET /echo HTTP/1.1\r\n\r\n"), cts.Token))).IsEqualTo("405");
        await Assert.That(StatusOf(await RequestAsync(Ascii("POST /other HTTP/1.1\r\n\r\n"), cts.Token))).IsEqualTo("404");

        await Assert.That(StatusOf(await RequestAsync(Ascii("POST /boom HTTP/1.1\r\n\r\n"), cts.Token))).IsEqualTo("500");
        await Assert.That(Log.Warnings).Count().IsEqualTo(1);
        await Assert.That(StatusOf(await RequestAsync(Ascii("POST /echo HTTP/1.1\r\n\r\n"), cts.Token))).IsEqualTo("200");
    }

    /// <summary>A waiting client closing is how it says the answer is no longer wanted, and the route learns of it while
    /// it still runs.</summary>
    [Test]
    public async Task A_route_learns_its_client_closed_while_it_runs() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var learned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routes = new Dictionary<string, Func<SteeringHttpRequest, CancellationToken, Task<SteeringHttpResponse>>> {
            ["/wait"] = async (request, ct) => {
                entered.SetResult();
                try {
                    await Task.Delay(Timeout.Infinite, request.Closed).WaitAsync(ct);
                } catch (OperationCanceledException) when (request.Closed.IsCancellationRequested) {
                    learned.SetResult();
                }

                return new SteeringHttpResponse(200, "{}"u8.ToArray());
            },
        };
        await using var endpoint = Endpoint(routes: routes);
        endpoint.TryBind(out _);

        var client = await ConnectAsync(cts.Token);
        await SendAsync(client, Ascii("POST /wait HTTP/1.1\r\nContent-Length: 2\r\n\r\n{}"), cts.Token);
        await entered.Task.WaitAsync(cts.Token);
        client.Dispose();

        await learned.Task.WaitAsync(cts.Token);
        await Assert.That(Log.Warnings).IsEmpty();
    }

    const string ModSession = "0f8fad5b-d9cb-469f-a165-70867728950e";

    ModAttachments Attachments(CaptureServerConnection server) =>
        new(server, new ModAttachmentStore(Daemons.Store.SteeringAttachmentsPath(Name), NullLogger.Instance), () => true,
            TimeProvider.System, NullLogger.Instance, offered: true);

    /// <summary>The routes over the socket, in the shapes the mod is written against.</summary>
    [Test]
    public async Task The_steering_routes_answer_over_the_socket() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new CaptureServerConnection();
        await using var attachments = Attachments(server);
        await using var endpoint = Endpoint(routes: new SteeringRoutes(attachments).Table());
        endpoint.TryBind(out _);

        var agentId  = ModAttachments.AgentIdFor(SessionIds.Canonical(ModSession)!);
        var dispatch = Guid.NewGuid();
        var row      = Guid.NewGuid();

        await Assert.That(await PostAsync("/attach", $$"""{"sessionId":"{{ModSession}}","processKey":"4242:start","controls":["interrupt"]}""", cts.Token))
            .IsEqualTo(("200", $$"""{"agentId":"{{agentId}}","pollIntervalMs":1000}"""));

        attachments.TakeInput(new SendInputCommand(agentId, "hello", null, dispatch));

        await Assert.That(await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":false,"processKey":"4242:start"}""", cts.Token)).IsEqualTo(("204", ""));
        attachments.TakeKey(agentId, "Escape");
        await Assert.That(await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":false,"processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("200", """{"interrupt":true}"""));
        await Assert.That(await PostAsync("/interrupted", $$"""{"agentId":"{{agentId}}","processKey":"4242:start","outcome":"aborted"}""", cts.Token))
            .IsEqualTo(("200", "{}"));
        await Assert.That(await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":true,"processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("200", $$"""{"dispatchId":"{{dispatch}}","text":"hello"}"""));
        await Assert.That(await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":true,"outstanding":"{{dispatch}}","processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("204", ""));
        await Assert.That(await PostAsync("/link", $$"""{"agentId":"{{agentId}}","dispatchId":"{{dispatch}}","sessionId":"{{ModSession}}","rowUuid":"{{row}}","processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("200", "{}"));
        await Assert.That(await PostAsync("/undelivered", $$"""{"agentId":"{{agentId}}","dispatchId":"{{Guid.NewGuid()}}","outcome":"rejected","reason":"stopped","processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("200", "{}"));
        await Assert.That(await PostAsync("/detach", $$"""{"agentId":"{{agentId}}","processKey":"4242:start"}""", cts.Token)).IsEqualTo(("200", "{}"));
        await Assert.That(await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":true,"processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("200", """{"gone":"detached","retry":false}"""));

        await Assert.That(server.AttachedRegistrations.Single().ProcessKey).IsEqualTo("4242:start");
        await Assert.That(server.AttachedRegistrations.Single().Controls).IsEquivalentTo([AttachedAgentControls.Interrupt]);
        await Assert.That(server.LinkReports).IsEquivalentTo([new ReportInputLinkRequest(dispatch, agentId, ModSession, row)]);
        await Assert.That(server.AgentUnregisteredCalls).IsEquivalentTo([agentId]);
    }

    /// <summary>Once the reply handing a dispatch over is written, a poll holding nothing shows it never reached the mod.</summary>
    [Test]
    public async Task A_handover_reply_the_mod_never_recorded_is_dropped_on_its_next_poll() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new CaptureServerConnection();
        await using var attachments = Attachments(server);
        await using var endpoint = Endpoint(routes: new SteeringRoutes(attachments).Table());
        endpoint.TryBind(out _);
        var agentId  = ModAttachments.AgentIdFor(SessionIds.Canonical(ModSession)!);
        var dispatch = Guid.NewGuid();
        await Assert.That((await PostAsync("/attach", $$"""{"sessionId":"{{ModSession}}","processKey":"4242:start"}""", cts.Token)).Item1).IsEqualTo("200");
        attachments.TakeInput(new SendInputCommand(agentId, "hello", null, dispatch));

        await Assert.That((await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":true,"processKey":"4242:start"}""", cts.Token)).Item1).IsEqualTo("200");
        await Assert.That(await PostAsync("/next", $$"""{"agentId":"{{agentId}}","idle":true,"processKey":"4242:start"}""", cts.Token)).IsEqualTo(("204", ""));
        await attachments.FlushReportsAsync();

        await Assert.That(server.AttachedRejections).IsEquivalentTo([(dispatch, agentId, "not_held_by_mod")]);
    }

    /// <summary>A report the daemon could not save is gone with a restart before the server takes it, so the mod is told
    /// to keep its own: it holds a report through any 5xx and sends it again.</summary>
    [Test]
    public async Task A_report_the_daemon_could_not_save_is_answered_so_the_mod_keeps_it() {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new CaptureServerConnection();
        await using var attachments = Attachments(server);
        await using var endpoint = Endpoint(routes: new SteeringRoutes(attachments).Table());
        endpoint.TryBind(out _);
        var agentId = ModAttachments.AgentIdFor(SessionIds.Canonical(ModSession)!);
        await Assert.That((await PostAsync("/attach", $$"""{"sessionId":"{{ModSession}}","processKey":"4242:start"}""", cts.Token)).Item1).IsEqualTo("200");

        var state = Daemons.Store.SteeringAttachmentsPath(Name);
        File.Delete(state);
        Directory.CreateDirectory(state);

        await Assert.That(await PostAsync("/link", $$"""{"agentId":"{{agentId}}","dispatchId":"{{Guid.NewGuid()}}","sessionId":"{{ModSession}}","rowUuid":"{{Guid.NewGuid()}}","processKey":"4242:start"}""", cts.Token))
            .IsEqualTo(("503", """{"error":"not_saved"}"""));
        await Assert.That((await PostAsync("/undelivered", $$"""{"agentId":"{{agentId}}","dispatchId":"{{Guid.NewGuid()}}","outcome":"rejected","reason":"stopped","processKey":"4242:start"}""", cts.Token)).Item1)
            .IsEqualTo("503");
    }

    [Test]
    [Arguments("/attach", "not json")]
    [Arguments("/attach", "null")]
    [Arguments("/attach", """{"sessionId":"not-a-session","processKey":"4242:start"}""")]
    [Arguments("/attach", """{"sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e"}""")]
    [Arguments("/attach", """{"sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","processKey":"4242:\u0007"}""")]
    [Arguments("/attach", """{"sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","processKey":"4242:start","replacesAgentId":"hosted-1"}""")]
    [Arguments("/attach", """{"sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","processKey":"4242:start","controls":"interrupt"}""")]
    [Arguments("/attach", """{"sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","processKey":"4242:start","controls":["interrupt",""]}""")]
    [Arguments("/attach", """{"sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","processKey":"4242:start","controls":["inter rupt"]}""")]
    [Arguments("/next", """{"agentId":"hosted-1","idle":true,"processKey":"4242:start"}""")]
    [Arguments("/next", """{"agentId":"mod-0123456789abcdef","idle":true,"outstanding":"not-a-dispatch","processKey":"4242:start"}""")]
    [Arguments("/next", """{"agentId":"mod-0123456789abcdef","idle":true}""")]
    [Arguments("/link", """{"agentId":"mod-0123456789abcdef","dispatchId":"5a8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90","sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","rowUuid":"6b8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90","processKey":"4242:\u0007"}""")]
    [Arguments("/link", """{"agentId":"mod-0123456789abcdef","dispatchId":"5a8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90","rowUuid":"6b8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90"}""")]
    [Arguments("/link", """{"agentId":"mod-0123456789abcdef","dispatchId":"00000000-0000-0000-0000-000000000000","sessionId":"0f8fad5b-d9cb-469f-a165-70867728950e","rowUuid":"6b8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90"}""")]
    [Arguments("/undelivered", """{"agentId":"mod-0123456789abcdef","dispatchId":"5a8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90","outcome":"lost","reason":"stopped"}""")]
    [Arguments("/undelivered", """{"agentId":"mod-0123456789abcdef","dispatchId":"5a8f3c5e-2b9e-4c1d-9f41-6b1c2a7d8e90","outcome":"rejected","reason":"not a token"}""")]
    [Arguments("/detach", """{"processKey":"4242:start"}""")]
    [Arguments("/permission", "not json")]
    [Arguments("/permission", "[]")]
    [Arguments("/permission", """{"tool_name":"Bash"}""")]
    [Arguments("/permission", """{"session_id":"not-a-session","tool_name":"Bash"}""")]
    [Arguments("/permission", """{"session_id":42,"tool_name":"Bash"}""")]
    [Arguments("/settled", "not json")]
    [Arguments("/settled", """{"tool_use_id":"toolu_1"}""")]
    [Arguments("/settled", """{"session_id":"0f8fad5b-d9cb-469f-a165-70867728950e","tool_use_id":42}""")]
    [Arguments("/settled", """{"session_id":"0f8fad5b-d9cb-469f-a165-70867728950e","subagent_id":""}""")]
    [Arguments("/interrupted", """{"agentId":"mod-0123456789abcdef","processKey":"1:x"}""")]
    [Arguments("/interrupted", """{"agentId":"mod-0123456789abcdef","processKey":"1:x","outcome":"stopped"}""")]
    [Arguments("/interrupted", """{"agentId":"not-an-agent","processKey":"1:x","outcome":"aborted"}""")]
    [Arguments("/interrupted", """{"agentId":"mod-0123456789abcdef","outcome":"aborted"}""")]
    public async Task A_body_a_route_does_not_take_is_refused(string path, string body) {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = new CaptureServerConnection();
        await using var attachments = Attachments(server);
        await using var endpoint = Endpoint(routes: new SteeringRoutes(attachments).Table());
        endpoint.TryBind(out _);

        await Assert.That(await PostAsync(path, body, cts.Token)).IsEqualTo(("400", """{"error":"invalid_request"}"""));
        await Assert.That(server.AttachedRegistrations).IsEmpty();
        await Assert.That(server.LinkReports).IsEmpty();
        await Assert.That(server.AttachedRejections).IsEmpty();
    }

    async Task<(string? Status, string Body)> PostAsync(string path, string json, CancellationToken ct) {
        var body     = Encoding.UTF8.GetBytes(json);
        var response = await RequestAsync([.. Ascii($"POST {path} HTTP/1.1\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n"), .. body], ct);
        var split    = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);

        return (StatusOf(response), split < 0 ? "" : response[(split + 4)..]);
    }

    async Task<Socket> ConnectAsync(CancellationToken ct) {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        try {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), ct);

            return socket;
        } catch {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The answer, or nothing when the endpoint dropped the connection, which can close it before the request
    /// is even written.</summary>
    async Task<string> RequestAsync(byte[] request, CancellationToken ct) {
        using var socket = await ConnectAsync(ct);

        try {
            await SendAsync(socket, request, ct);
        } catch (IOException) { }

        return await ReadToEndAsync(socket, ct);
    }

    static async Task SendAsync(Socket socket, byte[] bytes, CancellationToken ct) {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(bytes, ct);
    }

    /// <summary>Everything the endpoint wrote before it closed. A refusal can close on input it never read, which a
    /// peer may see as a reset once the answer is read.</summary>
    static async Task<string> ReadToEndAsync(Socket socket, CancellationToken ct) {
        using var received = new MemoryStream();
        var buffer = new byte[4096];

        try {
            while (await socket.ReceiveAsync(buffer, SocketFlags.None, ct) is var n and > 0) received.Write(buffer, 0, n);
        } catch (SocketException) { }

        return Encoding.Latin1.GetString(received.ToArray());
    }

    /// <summary>The status code, or null when the endpoint closed without answering.</summary>
    static string? StatusOf(string response) =>
        response.Length == 0 ? null : response.Split(' ', 3)[1];

    static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    static byte[] Garbage() => [
        .. Enumerable.Range(0, 256).Select(i => (byte)i).Where(b => b is not ((byte)'\r' or (byte)'\n')),
        .. "\r\n\r\n"u8.ToArray()
    ];
}
