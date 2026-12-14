using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class TelemetryRelayTests {
    const string DeviceId  = "0123456789abcdef0123456789abcdef";
    const string ServerUrl = "https://kurrent.kcap.ai";
    const string UserAgent = "kcap/1.5.0 (macos-arm64; cli)";

    static readonly DateTimeOffset Now   = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    static readonly TimeProvider   Clock = new FixedTimeProvider(Now);

    sealed record RecordedRequest(Uri Uri, string? Auth, string? UserAgent, string? LinkId, string Body);

    sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        public RecordingHandler(Func<HttpRequestMessage, HttpStatusCode> respond)
            : this(req => new HttpResponseMessage(respond(req))) { }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            request.Headers.TryGetValues(TelemetryRelay.LinkAnonymousIdHeader, out var linkVals);
            Requests.Add(new(
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                request.Headers.UserAgent.ToString(),
                linkVals?.FirstOrDefault(),
                body));

            return respond(request);
        }
    }

    static TelemetryEvent CliEvent(string command = "status", DateTimeOffset? at = null) =>
        new("cli_command_ran", new JsonObject {
            ["source"]        = "cli",
            ["command"]       = command,
            ["result"]        = "success",
            ["exit_code"]     = 0,
            ["secret_unused"] = "/Users/alice/private",
        }, at ?? Now);

    static TelemetryRelayTarget Target() => new(ServerUrl, "tok-abc", UserAgent);

    [Test]
    public async Task Relay_posts_batch_with_headers_install_id_and_links_anonymous_id_once() {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var state  = new TelemetryRelayState(Path.Combine(Path.GetDirectoryName(spoolPath)!, "telemetry-relay.json"));
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target, relayState: state);

        client.Enqueue(CliEvent("unknown_cmd"));
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();

        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        var first = handler.Requests[0];
        await Assert.That(first.Uri.ToString()).IsEqualTo($"{ServerUrl}/api/analytics/events");
        await Assert.That(first.Auth).IsEqualTo("Bearer tok-abc");
        await Assert.That(first.UserAgent).IsEqualTo(UserAgent);
        await Assert.That(first.LinkId).IsEqualTo(DeviceId);

        var ev = JsonNode.Parse(first.Body)!["events"]!.AsArray()[0]!.AsObject();
        await Assert.That(ev["event"]!.GetValue<string>()).IsEqualTo("cli_command_ran");
        await Assert.That(Guid.TryParse(ev["client_event_id"]!.GetValue<string>(), out var id) && id != Guid.Empty).IsTrue();
        var props = ev["properties"]!.AsObject();
        await Assert.That(props["install_id"]!.GetValue<string>()).IsEqualTo(DeviceId);
        await Assert.That(props["command"]!.GetValue<string>()).IsEqualTo("other");
        await Assert.That(props["secret_unused"]).IsNull();

        // Second flush to the same server omits the link header.
        client.Enqueue(CliEvent("status"));
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(handler.Requests[1].LinkId).IsNull();
    }

    static HttpResponseMessage AnalyticsDisabled403() =>
        new(HttpStatusCode.Forbidden) {
            Content = new StringContent("""{"code":"analytics_disabled","reason":"tenant_off"}"""),
        };

    [Test]
    public async Task Relay_403_analytics_disabled_clears_spool_and_never_falls_back_to_direct_posthog() {
        var handler = new RecordingHandler(_ => AnalyticsDisabled403());
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        spool.Append([CliEvent()], 0);
        client.Enqueue(CliEvent());

        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(handler.Requests[0].Uri.Host).IsEqualTo("kurrent.kcap.ai");
        await Assert.That(spool.DrainAll(0)).IsEmpty();
    }

    [Test]
    public async Task Relay_403_from_proxy_spills_without_wiping_spool() {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden) {
            Content = new StringContent("<html>403 Forbidden by WAF</html>"),
        });
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsFalse();
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Relay_400_permanent_rejection_drops_batch_instead_of_wedging_spool() {
        var handler = new RecordingHandler(_ => HttpStatusCode.BadRequest);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        spool.Append([CliEvent()], 0);
        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(spool.DrainAll(0)).IsEmpty();
    }

    [Test]
    public async Task Relay_400_on_first_batch_drops_only_that_batch_and_delivers_next() {
        var call = 0;
        var handler = new RecordingHandler(_ => ++call == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var state  = new TelemetryRelayState(Path.Combine(Path.GetDirectoryName(spoolPath)!, "telemetry-relay.json"));
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target, relayState: state);

        for (var i = 0; i < 125; i++) client.Enqueue(CliEvent("status", Now.AddSeconds(-i)));

        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(handler.Requests[0].LinkId).IsEqualTo(DeviceId);
        await Assert.That(handler.Requests[1].LinkId).IsEqualTo(DeviceId);
        await Assert.That(JsonNode.Parse(handler.Requests[1].Body)!["events"]!.AsArray().Count).IsEqualTo(25);
        await Assert.That(spool.DrainAll(0)).IsEmpty();
    }

    [Test]
    public async Task Relay_partial_batch_401_does_not_fall_back_and_retains_only_undelivered_events() {
        var call = 0;
        var handler = new RecordingHandler(_ => ++call == 1 ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        for (var i = 0; i < 125; i++) client.Enqueue(CliEvent("status", Now.AddSeconds(-i)));

        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(5))).IsFalse();
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(handler.Requests.All(r => r.Uri.Host == "kurrent.kcap.ai")).IsTrue();
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(25);
    }

    [Test]
    public async Task BuildBatches_drops_events_outside_server_timestamp_window() {
        var stale  = CliEvent("status", Now - TimeSpan.FromDays(8));
        var future = CliEvent("status", Now + TimeSpan.FromMinutes(10));
        var fresh  = CliEvent("setup", Now.AddMinutes(-1));

        var batches = TelemetryRelayPayload.BuildBatches(
            [stale, future, fresh], DeviceId, Capacitor.Telemetry.Catalog.TelemetryCatalog.Current, Now);

        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That(batches[0].Events.Count).IsEqualTo(1);
        var ev = JsonNode.Parse(batches[0].Body)!["events"]!.AsArray()[0]!.AsObject();
        await Assert.That(ev["properties"]!["command"]!.GetValue<string>()).IsEqualTo("setup");
    }

    [Test]
    public async Task Client_event_id_is_stable_across_different_batch_positions() {
        var a = CliEvent("status", Now.AddSeconds(-2));
        var b = CliEvent("setup", Now.AddSeconds(-1));

        var batch1 = TelemetryRelayPayload.BuildBatches([a, b], DeviceId, Capacitor.Telemetry.Catalog.TelemetryCatalog.Current, Now);
        var batch2 = TelemetryRelayPayload.BuildBatches([b], DeviceId, Capacitor.Telemetry.Catalog.TelemetryCatalog.Current, Now);

        var idInBatch1 = JsonNode.Parse(batch1[0].Body)!["events"]!.AsArray()[1]!["client_event_id"]!.GetValue<string>();
        var idInBatch2 = JsonNode.Parse(batch2[0].Body)!["events"]!.AsArray()[0]!["client_event_id"]!.GetValue<string>();
        await Assert.That(idInBatch1).IsEqualTo(idInBatch2);
    }

    [Test]
    public async Task Client_event_id_is_stable_across_spool_round_trip_that_strips_join_id() {
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool = new TelemetrySpool(spoolPath);
        var live  = new TelemetryEvent("cli_command_ran", new JsonObject {
            ["source"]    = "cli",
            ["command"]   = "setup",
            ["result"]    = "success",
            ["exit_code"] = 0,
            [SetupJoin.PropertyName] = "abcdef0123456789abcdef0123456789",
        }, Now);

        spool.Append([live], 0);
        var replayed = spool.DrainAll(0)[0];

        var liveBatch     = TelemetryRelayPayload.BuildBatches([live], DeviceId, Capacitor.Telemetry.Catalog.TelemetryCatalog.Current, Now);
        var replayedBatch = TelemetryRelayPayload.BuildBatches([replayed], DeviceId, Capacitor.Telemetry.Catalog.TelemetryCatalog.Current, Now);

        var liveNode     = JsonNode.Parse(liveBatch[0].Body)!["events"]!.AsArray()[0]!.AsObject();
        var replayedNode = JsonNode.Parse(replayedBatch[0].Body)!["events"]!.AsArray()[0]!.AsObject();

        await Assert.That(liveNode["properties"]![SetupJoin.PropertyName]!.GetValue<string>()).IsEqualTo("abcdef0123456789abcdef0123456789");
        await Assert.That(replayedNode["properties"]![SetupJoin.PropertyName]).IsNull();
        await Assert.That(liveNode["client_event_id"]!.GetValue<string>())
            .IsEqualTo(replayedNode["client_event_id"]!.GetValue<string>());
    }

    [Test]
    public async Task Relay_404_caches_unsupported_and_falls_back_to_direct_posthog() {
        var handler = new RecordingHandler(req =>
            req.RequestUri!.Host == "kurrent.kcap.ai" ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var state  = new TelemetryRelayState(Path.Combine(Path.GetDirectoryName(spoolPath)!, "telemetry-relay.json"));
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target, relayState: state);

        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(handler.Requests[0].Uri.Host).IsEqualTo("kurrent.kcap.ai");
        await Assert.That(handler.Requests[1].Uri.ToString()).IsEqualTo("https://phog.example/batch/");

        // Subsequent flush skips the unsupported server and goes directly to PostHog.
        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(3);
        await Assert.That(handler.Requests[2].Uri.Host).IsEqualTo("phog.example");
    }

    [Test]
    public async Task Relay_401_falls_back_to_direct_posthog() {
        var handler = new RecordingHandler(req =>
            req.RequestUri!.Host == "kurrent.kcap.ai" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(handler.Requests[1].Uri.ToString()).IsEqualTo("https://phog.example/batch/");
    }

    [Test]
    public async Task Relay_500_spills_without_falling_back_to_direct_posthog() {
        var handler = new RecordingHandler(_ => HttpStatusCode.InternalServerError);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsFalse();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Relay_transport_failure_marks_unreachable_and_backs_off_next_flush() {
        var handler = new RecordingHandler((Func<HttpRequestMessage, HttpResponseMessage>)(_ => throw new HttpRequestException("connect refused")));
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        client.Enqueue(CliEvent());
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsFalse();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(spool.UnreachableSince()).IsEqualTo(Now);

        // Second flush within the backoff window spools without attempting another HTTP request.
        client.Enqueue(CliEvent("setup"));
        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(2))).IsFalse();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Relay_chunks_over_100_events_and_sends_link_header_only_on_first_batch() {
        var handler = new RecordingHandler(_ => HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var state  = new TelemetryRelayState(Path.Combine(Path.GetDirectoryName(spoolPath)!, "telemetry-relay.json"));
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target, relayState: state);

        for (var i = 0; i < 125; i++) client.Enqueue(CliEvent("status", Now.AddSeconds(-i)));

        await Assert.That(await client.FlushAsync(DeviceId, TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
        await Assert.That(JsonNode.Parse(handler.Requests[0].Body)!["events"]!.AsArray().Count).IsEqualTo(100);
        await Assert.That(JsonNode.Parse(handler.Requests[1].Body)!["events"]!.AsArray().Count).IsEqualTo(25);
        await Assert.That(handler.Requests[0].LinkId).IsEqualTo(DeviceId);
        await Assert.That(handler.Requests[1].LinkId).IsNull();
    }

    [Test]
    public async Task Resolve_validates_local_token_expiry_and_server_binding() {
        using var tmp = TempDir.WithPathTo("tokens", out var tokensDir);
        var root   = new ConfigRoot(Path.GetDirectoryName(tokensDir)!, ManagedSource.None);
        var now    = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var clock  = new FixedTimeProvider(now);
        Directory.CreateDirectory(tokensDir);

        // No token file -> null
        await Assert.That(TelemetryRelay.Resolve(root, "work", ServerUrl, TelemetryStartup.CliSource, clock)).IsNull();

        // Expired token -> null
        WriteTokens(Path.Combine(tokensDir, "work.json"), new StoredTokens {
            AccessToken    = "expired",
            ExpiresAt      = now.AddSeconds(-10),
            GitHubUsername = "alice",
            ServerUrl      = ServerUrl,
        });
        await Assert.That(TelemetryRelay.Resolve(root, "work", ServerUrl, TelemetryStartup.CliSource, clock)).IsNull();

        // Legacy/unbound token (no ServerUrl) -> null (fail closed)
        WriteTokens(Path.Combine(tokensDir, "work.json"), new StoredTokens {
            AccessToken    = "legacy-unbound",
            ExpiresAt      = now.AddHours(1),
            GitHubUsername = "alice",
            ServerUrl      = null,
        });
        await Assert.That(TelemetryRelay.Resolve(root, "work", ServerUrl, TelemetryStartup.CliSource, clock)).IsNull();

        // Valid token bound to a different server -> null
        WriteTokens(Path.Combine(tokensDir, "work.json"), new StoredTokens {
            AccessToken    = "valid",
            ExpiresAt      = now.AddHours(1),
            GitHubUsername = "alice",
            ServerUrl      = "https://other.kcap.ai",
        });
        await Assert.That(TelemetryRelay.Resolve(root, "work", ServerUrl, TelemetryStartup.CliSource, clock)).IsNull();

        // Non-loopback plain HTTP -> null (never send bearer token in cleartext)
        WriteTokens(Path.Combine(tokensDir, "work.json"), new StoredTokens {
            AccessToken    = "valid-http",
            ExpiresAt      = now.AddHours(1),
            GitHubUsername = "alice",
            ServerUrl      = "http://remote.example.com",
        });
        await Assert.That(TelemetryRelay.Resolve(root, "work", "http://remote.example.com", TelemetryStartup.CliSource, clock)).IsNull();

        // Loopback plain HTTP -> allowed (local dev stack)
        WriteTokens(Path.Combine(tokensDir, "work.json"), new StoredTokens {
            AccessToken    = "valid-loopback",
            ExpiresAt      = now.AddHours(1),
            GitHubUsername = "alice",
            ServerUrl      = "http://localhost:5000",
        });
        await Assert.That(TelemetryRelay.Resolve(root, "work", "http://localhost:5000", TelemetryStartup.CliSource, clock)).IsNotNull();

        // Valid token bound to matching server -> resolves with desktop User-Agent
        WriteTokens(Path.Combine(tokensDir, "work.json"), new StoredTokens {
            AccessToken    = "valid-desktop",
            ExpiresAt      = now.AddHours(1),
            GitHubUsername = "alice",
            ServerUrl      = ServerUrl,
        });
        var resolved = TelemetryRelay.Resolve(root, "work", ServerUrl, TelemetryStartup.DesktopSource, clock);
        await Assert.That(resolved).IsNotNull();
        await Assert.That(resolved!.AccessToken).IsEqualTo("valid-desktop");
        await Assert.That(resolved.UserAgent.EndsWith("; desktop)")).IsTrue();
    }

    [Test]
    public async Task SendAlone_relays_when_signed_in_and_respects_403_refusal() {
        var handler = new RecordingHandler(_ => AnalyticsDisabled403());
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", Clock, 0,
            relay: Target);

        var switched = new TelemetryEvent("usage_data_switched", new JsonObject {
            ["source"] = "cli", ["state"] = "off", ["via"] = "cli_config",
        }, Now);

        await Assert.That(await client.SendAlone(switched, DeviceId, TimeSpan.FromSeconds(2))).IsFalse();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
        await Assert.That(handler.Requests[0].Uri.Host).IsEqualTo("kurrent.kcap.ai");
    }

    static void WriteTokens(string path, StoredTokens tokens) =>
        File.WriteAllText(path, JsonSerializer.Serialize(tokens, CapacitorJsonContext.Default.StoredTokens));

    sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
