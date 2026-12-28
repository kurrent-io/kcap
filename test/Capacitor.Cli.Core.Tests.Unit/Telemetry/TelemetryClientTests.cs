using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Diagnostics;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Telemetry;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class TelemetryClientTests {
    sealed class StubHandler(HttpStatusCode status, Exception? throws = null) : HttpMessageHandler {
        public int    Calls    { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken ct) {
            Calls++;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            if (throws is not null) throw throws;

            return new HttpResponseMessage(status);
        }
    }

    /// <summary>A catalog event, so a flush carrying it makes a request; the label tells spooled events apart.</summary>
    static TelemetryEvent Event(string label = "", DateTimeOffset? at = null) =>
        new("first_run", new JsonObject { ["source"] = "cli", ["label"] = label }, at ?? DateTimeOffset.UnixEpoch);

    static string Label(TelemetryEvent e) => e.Properties["label"]!.GetValue<string>();

    static IEnumerable<DateTimeOffset> Timestamps(string body) =>
        JsonNode.Parse(body)!["batch"]!.AsArray().Select(e => DateTimeOffset.Parse(e!["timestamp"]!.GetValue<string>(), CultureInfo.InvariantCulture));

    static readonly DateTimeOffset Offline = DateTimeOffset.UnixEpoch.AddMinutes(1);
    static readonly DateTimeOffset Fresh   = DateTimeOffset.UnixEpoch.AddMinutes(2);

    static TelemetryClient Client(StubHandler handler, string spoolPath, out TelemetrySpool spool, int optOuts = 0) {
        spool = new TelemetrySpool(spoolPath);
        return new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, optOuts);
    }

    // Deterministic stand-in for real elapsed time: FlushAsync calls GetTimestamp() once at
    // entry and once more (via GetElapsedTime) after the drain/serialize phase, so two calls
    // apart by a fixed step simulates "that phase alone took `step`" without racing real
    // wall-clock timing or needing an artificially slow spool.
    sealed class FakeTimeProvider(TimeSpan step) : TimeProvider {
        long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() {
            var t = _timestamp;
            _timestamp += step.Ticks;
            return t;
        }
    }

    [Test]
    public async Task Flush_with_empty_queue_makes_no_request() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out _);

        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(handler.Calls).IsEqualTo(0);
    }

    /// <summary>Events the catalog does not declare are never sent, and are not kept to be retried.</summary>
    [Test]
    public async Task Flush_of_only_undeclared_events_makes_no_request_and_clears_the_spool() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool);
        spool.Append([new TelemetryEvent("cli_command", [], DateTimeOffset.UnixEpoch)], 0);
        client.Enqueue(new TelemetryEvent("mcp_tool_called", [], DateTimeOffset.UnixEpoch));

        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(2))).IsTrue();

        await Assert.That(handler.Calls).IsEqualTo(0);
        await Assert.That(spool.DrainAll(0)).IsEmpty();
    }

    [Test]
    public async Task Flush_posts_queued_events() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out _);
        client.Enqueue(Event());

        var ok = await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(ok).IsTrue();
        await Assert.That(handler.Calls).IsEqualTo(1);
        await Assert.That(handler.LastBody!.Contains("first_run")).IsTrue();
        await Assert.That(handler.LastBody!.Contains("device-1")).IsTrue();
    }

    /// <summary>What older builds spooled under their own names is never read by this one, so a send that reaches the
    /// host deletes it; this build's own spools for other hosts stay.</summary>
    [Test]
    public async Task A_successful_flush_deletes_the_spools_older_builds_left() {
        using var tmp = new TempDir();
        string[] legacy = [
            tmp.CreateFile("telemetry-spool.jsonl", "{}\n"), tmp.CreateFile("telemetry-spool-0123456789abcdef.jsonl", "{}\n"),
            tmp.CreateFile("telemetry-spool.jsonl.unreachable", "x"),
        ];
        var other = tmp.CreateFile("telemetry-events-0123456789abcdef.jsonl", "{}\n");
        var failing = Client(new StubHandler(HttpStatusCode.ServiceUnavailable), tmp.PathTo("telemetry-events.jsonl"), out _);
        failing.Enqueue(Event());
        await failing.FlushAsync("device-1", TimeSpan.FromSeconds(2));
        await Assert.That(legacy.All(File.Exists)).IsTrue();

        var client = Client(new StubHandler(HttpStatusCode.OK), tmp.PathTo("telemetry-events.jsonl"), out _);
        client.Enqueue(Event());
        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(2))).IsTrue();

        await Assert.That(legacy.Where(File.Exists)).IsEmpty();
        await Assert.That(File.Exists(other)).IsTrue();
    }

    /// <summary>A spooled event goes out only through a sink built under the opt-out count it was spooled under. One
    /// spooled before an opt-out is dropped by a sink built after it, opt-in or not, and cleared with the spool.</summary>
    [Test]
    [Arguments(3, true)]
    [Arguments(2, false)]
    public async Task A_spooled_event_is_sent_only_under_the_opt_out_count_it_was_spooled_under(int spooledUnder, bool sent) {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool, optOuts: 3);
        spool.Append([Event(at: Offline)], spooledUnder);
        client.Enqueue(Event(at: Fresh));

        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(2))).IsTrue();

        await Assert.That(Timestamps(handler.LastBody!)).IsEquivalentTo(sent ? new[] { Offline, Fresh } : [Fresh]);
        await Assert.That(File.Exists(spoolPath)).IsFalse();
    }

    /// <summary>A spooled line with no opt-out count was not written by a sink that knew one, so it is never sent.</summary>
    [Test]
    public async Task A_spooled_event_without_an_opt_out_count_is_dropped() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out _);
        await File.WriteAllTextAsync(spoolPath,
            $$"""{"event":"first_run","properties":{"source":"cli"},"timestamp":"{{Offline:o}}"}""" + "\n");
        client.Enqueue(Event(at: Fresh));

        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(2))).IsTrue();

        await Assert.That(Timestamps(handler.LastBody!)).IsEquivalentTo([Fresh]);
        await Assert.That(File.Exists(spoolPath)).IsFalse();
    }

    [Test]
    public async Task Successful_flush_empties_the_queue() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out _);
        client.Enqueue(Event());

        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));
        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(handler.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Failed_flush_spills_to_the_spool() {
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool);
        client.Enqueue(Event());

        var ok = await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(ok).IsFalse();
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Network_exception_spills_rather_than_propagating() {
        var handler = new StubHandler(HttpStatusCode.OK, new HttpRequestException("offline"));
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool);
        client.Enqueue(Event());

        var ok = await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(ok).IsFalse();
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Spooled_events_are_replayed_on_the_next_flush() {
        var failing = new StubHandler(HttpStatusCode.ServiceUnavailable);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool   = new TelemetrySpool(spoolPath);

        var first = new TelemetryClient(failing, spool, "phc_test", "https://phog.example", TimeProvider.System, 0);
        first.Enqueue(Event(at: Offline));
        await first.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        var ok      = new StubHandler(HttpStatusCode.OK);
        var second  = new TelemetryClient(ok, spool, "phc_test", "https://phog.example", TimeProvider.System, 0);
        second.Enqueue(Event(at: Fresh));
        var flushed = await second.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(flushed).IsTrue();
        // Spooled events go before queued ones.
        await Assert.That(Timestamps(ok.LastBody!)).IsEquivalentTo([Offline, Fresh], CollectionOrdering.Matching);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Repeated_failures_do_not_duplicate_spooled_events() {
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool);
        client.Enqueue(Event());

        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));
        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
    }

    // Each clock read advances one second: the check before the drain sees 1s of a 1.5s budget and goes on,
    // the check after the build sees 2s and must spill rather than post.
    [Test]
    public async Task Budget_already_exhausted_by_drain_and_build_spills_without_a_request() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool   = new TelemetrySpool(spoolPath);
        var clock   = new FakeTimeProvider(TimeSpan.FromSeconds(1));
        var client  = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", clock, 0);
        client.Enqueue(Event());

        var ok = await client.FlushAsync("device-1", TimeSpan.FromSeconds(1.5));

        await Assert.That(ok).IsFalse();
        await Assert.That(handler.Calls).IsEqualTo(0);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
    }

    // Sanity check for the same fake clock: when the simulated drain/serialize phase leaves
    // budget to spare, the HTTP phase still proceeds normally and can succeed. Without this, a
    // bug that made the "exhausted" branch fire unconditionally would still pass the test above.
    [Test]
    public async Task Budget_with_time_remaining_after_drain_and_build_still_posts() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool   = new TelemetrySpool(spoolPath);
        var clock   = new FakeTimeProvider(TimeSpan.FromMilliseconds(1));
        var client  = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", clock, 0);
        client.Enqueue(Event());

        var ok = await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(ok).IsTrue();
        await Assert.That(handler.Calls).IsEqualTo(1);
    }

    /// The first request is held until released and succeeds; every later one fails.
    sealed class HeldThenFailingHandler : HttpMessageHandler {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _calls;

        public int Requests => Volatile.Read(ref _calls);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (Interlocked.Increment(ref _calls) > 1) return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            await Release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Test]
    public async Task An_overlapping_flush_never_clears_events_another_flush_spilled() {
        var handler = new HeldThenFailingHandler();
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, 0);

        client.Enqueue(Event("held"));
        var held = client.FlushAsync("device-1", TimeSpan.FromSeconds(10));
        client.Enqueue(Event("spilled"));
        var failing = client.FlushAsync("device-1", TimeSpan.FromSeconds(10));
        handler.Release.SetResult();

        await Assert.That(await held).IsTrue();
        await Assert.That(await failing).IsFalse();
        await Assert.That(spool.DrainAll(0).Select(Label)).IsEquivalentTo(["spilled"]);
    }

    [Test]
    public async Task A_flush_that_spends_its_budget_waiting_spills_its_queue_without_a_request() {
        var handler = new HeldThenFailingHandler();
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, 0);

        client.Enqueue(Event("held"));
        var held = client.FlushAsync("device-1", TimeSpan.FromSeconds(10));
        client.Enqueue(Event("waited"));
        var waited = client.FlushAsync("device-1", TimeSpan.FromMilliseconds(20));
        await Task.Delay(100);
        handler.Release.SetResult();

        await Assert.That(await held).IsTrue();
        await Assert.That(await waited).IsFalse();
        await Assert.That(handler.Requests).IsEqualTo(1);
        await Assert.That(spool.DrainAll(0).Select(Label)).IsEquivalentTo(["waited"]);
    }

    /// <summary>An opt-out leaves nothing for a later flush to send: neither what was queued nor what an
    /// earlier failure parked on disk. A stop that is only this process's own drops its queue but leaves the
    /// spool other processes share.</summary>
    [Test]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    public async Task After_a_stop_a_flush_sends_nothing_and_only_an_opt_out_empties_the_spool(bool optOut, int parked) {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool);
        spool.Append([Event("parked_event")], 0);
        client.Enqueue(Event("queued_event"));

        if (optOut) client.Discard();
        else client.Abandon();
        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(handler.Calls).IsEqualTo(0);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(parked);
    }

    /// <summary>A request already on the wire cannot be recalled, but if it fails it must not park its
    /// events for a later run to send.</summary>
    [Test]
    public async Task A_flush_in_flight_at_the_discard_does_not_spool_its_events_on_failure() {
        var handler = new GatedHandler(HttpStatusCode.ServiceUnavailable);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, 0);
        client.Enqueue(Event("in_flight_event"));

        var flush = client.FlushAsync("device-1", TimeSpan.FromSeconds(10));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.Discard();
        handler.Release.SetResult();
        await flush;

        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_discard_cancels_the_send_in_flight() {
        var handler = new GatedHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, 0);
        client.Enqueue(Event("in_flight_event"));

        var flush = client.FlushAsync("device-1", TimeSpan.FromSeconds(30));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.Discard();

        await Assert.That(await flush.WaitAsync(TimeSpan.FromSeconds(10))).IsFalse();
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
    }

    /// <summary>An opt-out saved by another process between the capture and the send stops the send and drops
    /// what it would have carried.</summary>
    [Test]
    public async Task A_send_whose_consent_was_withdrawn_does_not_start() {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool   = new TelemetrySpool(spoolPath);
        var consent = true;
        var client  = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, 0, () => consent);
        client.Enqueue(Event("captured_with_consent"));

        consent = false;

        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(10))).IsFalse();
        await Assert.That(handler.Calls).IsEqualTo(0);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);

        // Withdrawn, not shut: once the choice is back on, what is captured after goes out.
        consent = true;
        client.Enqueue(Event("captured_after_reconsent"));
        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(handler.Calls).IsEqualTo(1);
    }

    /// <summary>A consent withdrawn after a failed send keeps its events off the disk too.</summary>
    [Test]
    public async Task A_failed_send_does_not_spill_events_whose_consent_was_withdrawn() {
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool   = new TelemetrySpool(spoolPath);
        var asked   = 0;
        var client  = new TelemetryClient(handler, spool, "phc_test", "https://phog.example", TimeProvider.System, 0, () => ++asked == 1);
        client.Enqueue(Event("captured_with_consent"));

        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(10))).IsFalse();
        await Assert.That(handler.Calls).IsEqualTo(1);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(0);
    }

    /// <summary>A host whose packets are dropped holds the flush for the connect bound, not the whole
    /// budget, and the next flushes spool without trying. The limit sits between the two: how late a
    /// loaded host fires the bound's timer is not what this measures.</summary>
    [Test]
    public async Task A_host_that_never_answers_costs_the_flush_only_the_connect_bound() {
        using var host = new SilentHost();
        using var tmp  = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var spool  = new TelemetrySpool(spoolPath);
        var client = new TelemetryClient(FailFastConnect.Handler(), spool, "phc_test", host.HttpsUrl, TimeProvider.System, 0);
        client.Enqueue(Event());

        var clock = Stopwatch.StartNew();
        await Assert.That(await client.FlushAsync("device-1", TimeSpan.FromSeconds(5))).IsFalse();

        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(3));
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1);
        await Assert.That(spool.UnreachableSince() is not null).IsTrue();
    }

    [Test]
    [Arguments(1, 0)]
    [Arguments(16, 1)]
    public async Task A_flush_soon_after_the_host_was_unreachable_spools_without_sending(int minutesAgo, int sends) {
        var handler = new StubHandler(HttpStatusCode.OK);
        using var tmp = TempDir.WithPathTo("spool.jsonl", out var spoolPath);
        var client  = Client(handler, spoolPath, out var spool);
        spool.MarkUnreachable(DateTimeOffset.UtcNow.AddMinutes(-minutesAgo));
        client.Enqueue(Event());

        await client.FlushAsync("device-1", TimeSpan.FromSeconds(2));

        await Assert.That(handler.Calls).IsEqualTo(sends);
        await Assert.That(spool.DrainAll(0).Count).IsEqualTo(1 - sends);
        await Assert.That(spool.UnreachableSince() is null).IsEqualTo(sends == 1)
            .Because("a send that gets through ends the backoff for every process");
    }

    sealed class GatedHandler(HttpStatusCode status) : HttpMessageHandler {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);

            return new HttpResponseMessage(status);
        }
    }
}
