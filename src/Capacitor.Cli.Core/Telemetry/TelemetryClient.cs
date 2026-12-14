using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// Queues events and ships them to PostHog's <c>/batch/</c> endpoint under a wall-clock budget.
/// A flush that fails for any reason spills to the spool instead of retrying inline — the
/// caller is on a user's command path and must not wait on a broken network.
/// </summary>
/// <param name="optOuts">The saved opt-out count this sink was built under: stamped on what it spools, and the only
/// count whose spooled lines it replays.</param>
/// <param name="consent">The saved choice, asked before a send or a spill, for a process that outlives an opt-out
/// saved by another: false withdraws the send and drops what is queued and spooled; null, a choice that cannot be
/// read, sends and spools nothing but leaves the spool. Omitted for a process that never needs it.</param>
public sealed class TelemetryClient(
        HttpMessageHandler handler, TelemetrySpool spool, string token, string endpoint,
        TimeProvider timeProvider, int optOuts, Func<bool?>? consent = null,
        Func<TelemetryRelayTarget?>? relay = null, TelemetryRelayState? relayState = null) : ITelemetrySink {
    readonly List<TelemetryEvent> _queue = [];
    readonly Lock                 _flushLock = new();
    Task<bool>                    _lastFlush = Task.FromResult(true);
    readonly Lock                    _discardLock = new();
    volatile bool                    _discarded;
    CancellationTokenSource?         _sending;
    bool                             _legacyCleared;

    readonly TimeProvider _clock = timeProvider;

    /// <summary>How long after a send fails to reach the host every flush spools instead of trying:
    /// a blocked network then costs one connect timeout per window rather than one per command.</summary>
    internal static readonly TimeSpan UnreachableBackoff = TimeSpan.FromMinutes(15);

    public void Enqueue(TelemetryEvent e) {
        lock (_queue) _queue.Add(e);
    }

    /// <summary>
    /// The caller is turning telemetry off: drops the queue and the spool, and stops any flush still
    /// waiting its turn from sending or spilling. A request already on the wire cannot be recalled,
    /// but if it fails its events are dropped rather than parked for a later run to send.
    /// </summary>
    public void Discard() => Drop(latch: true);

    public void Abandon() => Drop(latch: true, clearSpool: false);

    /// <summary>
    /// A consent another process withdrew: what is queued or spooled goes, but the client is not shut, so
    /// events captured after the choice goes back on are sent as usual.
    /// </summary>
    void Withdraw() => Drop(latch: false);

    enum RelayOutcome { Delivered, Refused, Fallback, Failed, Stopped }

    public async Task<bool> SendAlone(TelemetryEvent e, string distinctId, TimeSpan budget) {
        try {
            var start = _clock.GetTimestamp();
            if (ResolveRelay() is { } target) {
                var batches = TelemetryRelayPayload.BuildBatches([e], distinctId, TelemetryCatalog.Current);
                if (batches.Count == 0) return false;

                var outcome = await PostRelayBatchesAsync(target, batches, distinctId, start, budget, registerSending: false);
                if (outcome == RelayOutcome.Delivered) return true;
                if (outcome is RelayOutcome.Refused or RelayOutcome.Failed or RelayOutcome.Stopped) return false;
            }

            var remaining = budget - _clock.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return false;
            if (PostHogPayload.Build([e], token, distinctId, TelemetryCatalog.Current) is not { } body) return false;

            using var http    = new HttpClient(handler, disposeHandler: false) { Timeout = remaining };
            using var cts     = new CancellationTokenSource(remaining, _clock);
            using var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await http.PostAsync($"{endpoint.TrimEnd('/')}/batch/", content, cts.Token);

            return response.IsSuccessStatusCode;
        } catch {
            return false;
        }
    }

    TelemetryRelayTarget? ResolveRelay() {
        if (relay?.Invoke() is not { } target) return null;
        if (relayState is not null && relayState.IsUnsupported(target.ServerUrl, _clock.GetUtcNow())) return null;
        return target;
    }

    async Task<RelayOutcome> PostRelayBatchesAsync(
            TelemetryRelayTarget target, IReadOnlyList<string> batches, string distinctId,
            long start, TimeSpan budget, bool registerSending) {
        var shouldLink = TelemetryRelayPayload.IsInstallId(distinctId)
                      && (relayState is null || !relayState.IsLinked(target.ServerUrl, distinctId));

        for (var i = 0; i < batches.Count; i++) {
            var remaining = budget - _clock.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return RelayOutcome.Failed;

            using var http = new HttpClient(handler, disposeHandler: false) { Timeout = remaining };
            using var cts  = new CancellationTokenSource(remaining, _clock);

            if (registerSending) {
                var saved     = consent?.Invoke();
                var withdrawn = saved == false;
                if (consent is not null && saved is null) return RelayOutcome.Failed;
                lock (_discardLock) {
                    if (_discarded) return RelayOutcome.Stopped;
                    if (!withdrawn) _sending = cts;
                }
                if (withdrawn) {
                    Withdraw();
                    return RelayOutcome.Stopped;
                }
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{target.ServerUrl}{TelemetryRelay.EventsPath}");
            request.Content = new StringContent(batches[i], Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.AccessToken);
            request.Headers.TryAddWithoutValidation("User-Agent", target.UserAgent);
            if (shouldLink && i == 0)
                request.Headers.TryAddWithoutValidation(TelemetryRelay.LinkAnonymousIdHeader, distinctId);

            HttpResponseMessage response;
            try {
                response = await http.SendAsync(request, cts.Token);
            } catch {
                return RelayOutcome.Failed;
            } finally {
                if (registerSending) lock (_discardLock) _sending = null;
            }

            using (response) {
                if (response.IsSuccessStatusCode) {
                    if (shouldLink && i == 0) {
                        relayState?.MarkLinked(target.ServerUrl, distinctId);
                        shouldLink = false;
                    }
                    continue;
                }

                // Only a server analytics_disabled refusal drops the spool; a WAF/proxy 403 spills for retry.
                if (response.StatusCode == HttpStatusCode.Forbidden) {
                    var body = await ReadBodySafeAsync(response, cts.Token);
                    return body.Contains("analytics_disabled", StringComparison.Ordinal) ? RelayOutcome.Refused : RelayOutcome.Failed;
                }

                // Permanent client rejections never succeed on retry: drop the batch instead of wedging the spool.
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity)
                    return RelayOutcome.Refused;

                // Never fall back to direct PostHog once an earlier batch already landed via relay (would duplicate it).
                if (i > 0) return RelayOutcome.Failed;

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) {
                    relayState?.MarkUnsupported(target.ServerUrl, _clock.GetUtcNow() + TelemetryRelayState.UnsupportedTtl);
                    return RelayOutcome.Fallback;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized) return RelayOutcome.Fallback;

                return RelayOutcome.Failed;
            }
        }

        return RelayOutcome.Delivered;
    }

    static async Task<string> ReadBodySafeAsync(HttpResponseMessage response, CancellationToken ct) {
        try {
            return response.Content is null ? "" : await response.Content.ReadAsStringAsync(ct);
        } catch {
            return "";
        }
    }

    void Drop(bool latch, bool clearSpool = true) {
        lock (_discardLock) {
            if (latch) _discarded = true;
            // First, and inside the lock: a send registered but not yet begun then fails its token check
            // instead of going out. The flush unregisters under this lock before disposing, so the
            // source is live here; its callbacks never take this lock.
            try { _sending?.Cancel(); } catch (ObjectDisposedException) { }
            lock (_queue) _queue.Clear();
            if (clearSpool) try { spool.Clear(); } catch { /* ignored */ }
        }
    }

    // Under the lock, so a spill can never land after the discard cleared the spool. A consent withdrawn
    // since the capture keeps the events off the disk as well as off the wire; one that cannot be read keeps
    // these events off it but leaves the spool to the next reader.
    void Spill(List<TelemetryEvent> queued) {
        lock (_discardLock) {
            if (_discarded) return;
            switch (consent?.Invoke()) {
                case false:
                    Withdraw();
                    return;
                case null when consent is not null:
                    return;
            }
            spool.Append(queued, optOuts);
        }
    }

    /// <summary>Ships queued + previously spooled events. Returns false when nothing reached
    /// PostHog, in which case everything has been spooled for a later attempt.
    ///
    /// <paramref name="budget"/> bounds this WHOLE call, not just the HTTP phase: timing starts
    /// here, before <see cref="TelemetrySpool.DrainAll"/> (disk I/O, up to 2000 spooled lines)
    /// and <see cref="PostHogPayload.Build"/> (serializing the whole batch) — both of which run
    /// synchronously on the caller's command path (<c>CliTelemetry.CaptureNow</c>, the
    /// ProcessExit handler). Without that, a slow disk with a large spool could stall a command
    /// well past the intended budget before the HTTP phase even started timing.
    ///
    /// Flushes run one at a time: each drains, appends to and clears the same spool, so an overlapping
    /// one could clear events another had just spilled. Waiting for an earlier flush counts against
    /// the budget, and a flush whose wait used it all spills its queue without draining the spool.</summary>
    public Task<bool> FlushAsync(string distinctId, TimeSpan budget) {
        var start = _clock.GetTimestamp();

        lock (_flushLock) {
            var prior = _lastFlush;
            return _lastFlush = FlushAfterAsync(prior, start, distinctId, budget);
        }
    }

    async Task<bool> FlushAfterAsync(Task<bool> prior, long start, string distinctId, TimeSpan budget) {
        try {
            await prior;
        } catch {
            // An earlier flush's failure is its own; this one still runs and must not throw.
        }

        if (_discarded) return false;

        List<TelemetryEvent> queued;
        lock (_queue) {
            queued = [.. _queue];
            _queue.Clear();
        }

        if (_clock.GetElapsedTime(start) >= budget) {
            Spill(queued);
            return false;
        }

        try {
            // Drained outside the queue lock, so a concurrent Enqueue never waits on disk, and inside the try,
            // since nothing here may throw to the NativeAOT runtime. DrainAll reads without taking, so only the
            // queued events are spilled on failure; re-spilling the spooled ones would duplicate them.
            var spooled = spool.DrainAll(optOuts);
            var pending = new List<TelemetryEvent>(spooled.Count + queued.Count);
            pending.AddRange(spooled);   // spool first: previously-failed events keep their place in the funnel
            pending.AddRange(queued);

            if (pending.Count == 0) return true;

            if (spool.UnreachableSince() is { } since && _clock.GetUtcNow() - since is var age
             && age >= TimeSpan.Zero && age < UnreachableBackoff) {
                Spill(queued);
                return false;
            }

            if (ResolveRelay() is { } target) {
                var batches = TelemetryRelayPayload.BuildBatches(pending, distinctId, TelemetryCatalog.Current);
                if (batches.Count == 0) {
                    spool.Clear();
                    return true;
                }

                var outcome = await PostRelayBatchesAsync(target, batches, distinctId, start, budget, registerSending: true);
                switch (outcome) {
                    case RelayOutcome.Delivered:
                        spool.Clear();
                        spool.ClearUnreachable();
                        if (!_legacyCleared) {
                            _legacyCleared = true;
                            spool.ClearLegacy();
                        }
                        return true;

                    case RelayOutcome.Refused:
                        // Server explicitly refused usage data (tenant_off / call_home_off / service_identity):
                        // honour the refusal and never fall back to direct PostHog.
                        spool.Clear();
                        return true;

                    case RelayOutcome.Stopped:
                        return false;

                    case RelayOutcome.Failed:
                        Spill(queued);
                        return false;

                    case RelayOutcome.Fallback:
                        break;
                }
            }

            // Nothing the catalog declares: nothing to send, and nothing worth keeping to retry.
            if (PostHogPayload.Build(pending, token, distinctId, TelemetryCatalog.Current) is not { } body) {
                spool.Clear();
                return true;
            }

            // Whatever the drain + build above already spent comes out of the budget before the
            // HTTP phase gets any of it. If that alone exhausted it, a request could not finish
            // in time regardless of how it's timed out — spill instead of starting one that has
            // no chance of completing within budget.
            var remaining = budget - _clock.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) {
                Spill(queued);
                return false;
            }

            using var http = new HttpClient(handler, disposeHandler: false) { Timeout = remaining };
            using var cts  = new CancellationTokenSource(remaining, _clock);
            using var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            // Re-checked after the drain and build, under the lock Discard takes: an opt-out before this
            // point starts no send, and one after it cancels the send in flight.
            var saved     = consent?.Invoke();
            var withdrawn = saved == false;
            if (consent is not null && saved is null) {
                Spill(queued);
                return false;
            }
            lock (_discardLock) {
                if (_discarded) return false;
                if (!withdrawn) _sending = cts;
            }

            if (withdrawn) {
                Withdraw();
                return false;
            }

            HttpResponseMessage response;
            try {
                response = await http.PostAsync($"{endpoint.TrimEnd('/')}/batch/", content, cts.Token);
            } catch when (!cts.IsCancellationRequested || _clock.GetElapsedTime(start) >= budget) {
                // Anything but a send a discard or a withdrawn consent cancelled: the connect bound, a
                // refusal, a name that does not resolve, or a host too slow for the budget.
                spool.MarkUnreachable(_clock.GetUtcNow());
                throw;
            } finally {
                lock (_discardLock) _sending = null;
            }

            if (!response.IsSuccessStatusCode) {
                Spill(queued);
                return false;
            }

            spool.Clear();
            spool.ClearUnreachable();
            if (!_legacyCleared) {
                _legacyCleared = true;
                spool.ClearLegacy();
            }
            return true;
        } catch {
            // Telemetry code must NEVER throw: under NativeAOT this becomes SIGABRT. Any exception —
            // whether from draining the spool, building the payload, setting the budget, network/serialization errors, or
            // anything else — spills the queued events for replay, exactly like a failed POST.
            Spill(queued);
            return false;
        }
    }
}
