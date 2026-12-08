using System.Text;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>A writer that holds every write until <paramref name="released"/> is true or another write arrives, so
/// two callers able to write at the same time are made to, and records whether they did.</summary>
sealed class OverlapProbeWriter(Func<bool> released) : TextWriter {
    readonly StringBuilder text = new();
    int inside, overlapped;

    public bool Overlapped => Volatile.Read(ref overlapped) == 1;

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value) {
        if (Interlocked.Increment(ref inside) > 1) Volatile.Write(ref overlapped, 1);

        try {
            if (!SpinWait.SpinUntil(() => Overlapped || released(), TimeSpan.FromSeconds(30)))
                throw new TimeoutException("a write was held for 30s and nothing released it");

            lock (text) text.Append(value);
        } finally {
            Interlocked.Decrement(ref inside);
        }
    }

    public override string ToString() {
        lock (text) return text.ToString();
    }
}
