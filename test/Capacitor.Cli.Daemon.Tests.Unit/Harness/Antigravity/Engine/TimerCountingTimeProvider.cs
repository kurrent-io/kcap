using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

/// <summary>Fake time that counts the timers created on it, so a test can advance only once the code under test is
/// actually waiting: an advance made before a delay's timer exists would not fire it.</summary>
internal sealed class TimerCountingTimeProvider : TimeProvider {
    int _timers;
    readonly List<TimeSpan> _dueTimes = [];

    public FakeTimeProvider Fake { get; } = new();

    public int Timers => Volatile.Read(ref _timers);

    public override DateTimeOffset GetUtcNow() => Fake.GetUtcNow();

    public override long GetTimestamp() => Fake.GetTimestamp();

    public override long TimestampFrequency => Fake.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => Fake.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
        // Counted only once it exists, so a test that waits for the count never advances ahead of the timer.
        var timer = Fake.CreateTimer(callback, state, dueTime, period);
        lock (_dueTimes) _dueTimes.Add(dueTime);
        Interlocked.Increment(ref _timers);

        return timer;
    }

    public void Advance(TimeSpan by) => Fake.Advance(by);

    /// <summary>Waits, in real time, until at least <paramref name="count"/> timers have been created.</summary>
    public async Task WaitForTimers(int count) {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (Timers < count) await Task.Delay(5, guard.Token);
    }

    /// <summary>Waits, in real time, until a timer due in <paramref name="due"/> has been created.</summary>
    public async Task WaitForTimer(TimeSpan due) {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (true) {
            lock (_dueTimes)
                if (_dueTimes.Contains(due)) return;

            await Task.Delay(5, guard.Token);
        }
    }
}
