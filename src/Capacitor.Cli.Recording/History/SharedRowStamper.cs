using Capacitor.Cli.Core;

namespace Capacitor.Cli.Recording.History;

/// <summary>One source's stamper under two readers of its lines, the one sending them and the one keeping history. Both get
/// the same answer for a line, because the placement is kept until each has the line for good.</summary>
sealed class SharedRowStamper {
    readonly IRowStamper _inner;
    readonly Lock        _gate = new();

    int _sent = -1;
    int _kept = -1;
    int _told = -1;

    public SharedRowStamper(IRowStamper inner) {
        _inner  = inner;
        Sending = new View(this, line => _sent = line);
        Keeping = new View(this, line => _kept = line);
    }

    public IRowStamper Sending { get; }
    public IRowStamper Keeping { get; }

    /// <summary>Nothing more is kept for history, so what was sent is all there is to wait for.</summary>
    public void StopKeeping() => Acknowledge(() => _kept = int.MaxValue);

    void Acknowledge(Action move) {
        lock (_gate) {
            move();

            var both = Math.Min(_sent, _kept);
            if (both <= _told) return;

            _told = both;
            _inner.Acknowledged(both);
        }
    }

    sealed class View(SharedRowStamper shared, Action<int> move) : IRowStamper {
        public LineStamp? StampFor(int lineNumber, string rawLine) => shared._inner.StampFor(lineNumber, rawLine);

        public bool IsReady => shared._inner.IsReady;

        public void Acknowledged(int throughLine) => shared.Acknowledge(() => move(throughLine));
    }
}
