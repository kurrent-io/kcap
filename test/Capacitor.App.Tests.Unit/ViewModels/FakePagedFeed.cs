using Capacitor.App.ViewModels;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A hand-driven paged feed: the test queues a seed, appended lines, an older page or a verdict, and each raises Changed.
sealed class FakePagedFeed : IPagedTranscriptFeed {
    readonly Lock _lock = new();
    readonly List<ProjectedLine> _lines = [];
    readonly List<ProjectedLine> _older = [];
    FeedStatus _status = FeedStatus.Ok;
    bool _verdictRead;
    bool _hasOlder;
    long? _offset;

    public event Action? Changed;
    public int OlderRequests { get; private set; }
    public int Disposals { get; private set; }

    public bool HasOlder { get { lock (_lock) return _hasOlder; } }
    public bool HasUndrainedOlder { get { lock (_lock) return _older.Count > 0; } }
    public bool PrefetchesOlder => false;
    public bool PagesBackWhileLive { get; init; } = true;
    public bool ReadsOffUiThread { get; init; }
    /// Whether any read ran on the UI thread.
    public bool ReadOnUiThread { get; private set; }
    public bool HasPendingChanges { get { lock (_lock) return _lines.Count > 0 || _older.Count > 0 || _status != FeedStatus.Ok && !_verdictRead; } }
    public long? CurrentOffset { get { lock (_lock) return _offset; } }

    /// The first window: replaces everything, as a Reset.
    public void Seed(bool hasOlder, params ProjectedLine[] lines) {
        lock (_lock) {
            _lines.Clear();
            _lines.AddRange(lines);
            _status = FeedStatus.Reset;
            _hasOlder = hasOlder;
            Advance(lines);
        }
        Changed?.Invoke();
    }

    public void Append(params ProjectedLine[] lines) {
        lock (_lock) {
            _lines.AddRange(lines);
            Advance(lines);
        }
        Changed?.Invoke();
    }

    public void PageOlder(bool hasOlder, params ProjectedLine[] lines) {
        lock (_lock) {
            _older.InsertRange(0, lines);
            _hasOlder = hasOlder;
        }
        Changed?.Invoke();
    }

    public void Refuse(FeedStatus status) {
        lock (_lock) {
            _status = status;
            _verdictRead = false;
        }
        Changed?.Invoke();
    }

    public bool RequestOlder() {
        lock (_lock) {
            OlderRequests++;
            return _hasOlder;
        }
    }

    public FeedRead ReadAppended() {
        ReadOnUiThread |= Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
        lock (_lock) {
            if (_status is FeedStatus.Missing or FeedStatus.Failed) {
                _verdictRead = true;
                return new(_status, []);
            }
            var read = new FeedRead(_status, [.. _lines], _status == FeedStatus.Reset ? _offset + 1 : null) { Older = [.. _older] };
            _status = FeedStatus.Ok;
            _lines.Clear();
            _older.Clear();
            return read;
        }
    }

    void Advance(ProjectedLine[] lines) {
        if (lines.Length > 0) _offset = Math.Max(_offset ?? 0, lines.Max(l => l.Offset));
    }

    public void Dispose() { lock (_lock) Disposals++; }
}
