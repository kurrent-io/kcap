using Capacitor.Cli.Core.Telemetry;

namespace Capacitor.Tests.Helpers;

/// <summary>
/// Keeps what a <see cref="CliTelemetry"/> captures instead of shipping it. One per facade, so what
/// a test reads back was written by the facade that test built and by nothing else.
/// </summary>
public sealed class RecordingTelemetrySink : ITelemetrySink {
    readonly List<TelemetryEvent> _events = [];

    public IReadOnlyList<TelemetryEvent> Events {
        get { lock (_events) return [.. _events]; }
    }

    public IReadOnlyList<string> Names {
        get { lock (_events) return [.. _events.Select(e => e.Name)]; }
    }

    /// <summary>How many times the facade asked to ship — a flush with nothing queued still counts.</summary>
    public int Flushes { get; private set; }

    public void Enqueue(TelemetryEvent e) {
        lock (_events) _events.Add(e);
    }

    readonly List<(string DistinctId, IReadOnlyList<TelemetryEvent> Events)> _sent = [];
    int _flushed;

    /// <summary>Each send's distinct id and the events it carried — a flush, what was queued since the last one — in order.</summary>
    public IReadOnlyList<(string DistinctId, IReadOnlyList<TelemetryEvent> Events)> Sent {
        get { lock (_events) return [.. _sent]; }
    }

    public Task<bool> FlushAsync(string distinctId, TimeSpan budget) {
        lock (_events) {
            Flushes++;
            _sent.Add((distinctId, [.. _events.Skip(_flushed)]));
            _flushed = _events.Count;
        }

        return Task.FromResult(true);
    }

    public Task<bool> SendAlone(TelemetryEvent e, string distinctId, TimeSpan budget) {
        lock (_events) _sent.Add((distinctId, [e]));

        return Task.FromResult(true);
    }

    public bool Discarded { get; private set; }
    public bool Abandoned { get; private set; }

    public void Discard() {
        Discarded = true;
        Clear();
    }

    public void Abandon() {
        Abandoned = true;
        Clear();
    }

    void Clear() {
        lock (_events) {
            _events.Clear();
            _flushed = 0;
        }
    }
}
