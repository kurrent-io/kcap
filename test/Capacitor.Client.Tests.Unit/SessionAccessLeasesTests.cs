using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Subjects;

namespace Capacitor.Client.Tests.Unit;

public class SessionAccessLeasesTests {
    [Test]
    public async Task Tracks_current_sessions_without_rejoining_unchanged_entries_and_releases_every_lease() {
        using var sessions = new BehaviorSubject<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> {
            ["s1"] = "a1",
        });
        var acquired = new List<string>();
        var released = new List<string>();
        var subscriptions = new SessionAccessLeases(sessions, id => {
            acquired.Add(id);
            return Disposable.Create(() => released.Add(id));
        }, ImmediateScheduler.Instance);
        sessions.OnNext(new Dictionary<string, string> { ["s1"] = "a1", ["s2"] = "a2" });
        sessions.OnNext(new Dictionary<string, string> { ["s2"] = "a2" });
        await Assert.That(acquired).IsEquivalentTo(["s1", "s2"]);
        await Assert.That(released).IsEquivalentTo(["s1"]);
        subscriptions.Dispose();
        sessions.OnNext(new Dictionary<string, string> { ["s3"] = "a3" });
        await Assert.That(acquired).IsEquivalentTo(["s1", "s2"]);
        await Assert.That(released).IsEquivalentTo(["s1", "s2"]);
    }

    /// <summary>A lease taken while the holder is being disposed is given back with the rest, not left held.</summary>
    [Test]
    public async Task A_lease_taken_during_disposal_is_given_back() {
        using var sessions = new Subject<IReadOnlyDictionary<string, string>>();
        using var acquiring = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var released = 0;
        var holder = new SessionAccessLeases(sessions, _ => {
            acquiring.Set();
            proceed.Wait();
            return Disposable.Create(() => Interlocked.Increment(ref released));
        }, TaskPoolScheduler.Default);

        sessions.OnNext(new Dictionary<string, string> { ["s1"] = "a1" });
        await Task.Run(acquiring.Wait).WithinDeadlineAsync("the lease being taken");
        var disposing = Task.Run(holder.Dispose);
        await Task.Delay(50);
        proceed.Set();
        await disposing.WithinDeadlineAsync("the holder to dispose");

        await Assert.That(Volatile.Read(ref released)).IsEqualTo(1);
    }
}
