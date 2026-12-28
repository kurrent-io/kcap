using System.Globalization;

namespace Capacitor.Cli.Core.Tests.Unit;

public class DaemonRestartMarkerTests {
    [Test]
    public async Task Write_then_read_round_trips() {
        using var daemons = new TempDaemonStore();
        var when = new DateTimeOffset(2026, 6, 25, 12, 3, 0, TimeSpan.Zero);

        DaemonRestartMarker.Write(daemons.Store, "laptop", new DaemonRestartMarker("v0.4.11", "self-detected", when));
        var read = DaemonRestartMarker.TryRead(daemons.Store, "laptop");

        await Assert.That(read).IsNotNull();
        await Assert.That(read!.RunningVersion).IsEqualTo("v0.4.11");
        await Assert.That(read.Reason).IsEqualTo("self-detected");
        await Assert.That(read.QueuedAt).IsEqualTo(when);
    }

    [Test]
    public async Task Only_a_self_detected_restart_claims_a_newer_binary() {
        var when = DateTimeOffset.UnixEpoch;

        await Assert.That(new DaemonRestartMarker("v1", "self-detected", when).Describe()).Contains("newer binary detected on disk");
        await Assert.That(new DaemonRestartMarker("v1", "requested", when).Describe()).DoesNotContain("newer binary");
        await Assert.That(new DaemonRestartMarker("v1", "turn-boundary", when).Describe()).Contains("at the next turn boundary");
        await Assert.That(new DaemonRestartMarker("v1", "when-idle", when).Describe()).Contains("once no agents are left");
    }

    /// <summary>A line states its reason, the running version and the queue time once each: appending the raw reason
    /// code after a sentence that already carries it reads as two reasons.</summary>
    [Test]
    public async Task A_line_states_its_reason_and_the_queued_time_once() {
        var when   = new DateTimeOffset(2026, 12, 8, 12, 19, 0, TimeSpan.Zero);
        var queued = when.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        foreach (var reason in new[] { "self-detected", "turn-boundary", "when-idle", "requested" }) {
            var line = new DaemonRestartMarker("1.4.2", reason, when).Describe();

            await Assert.That(Occurrences(line, "1.4.2")).IsEqualTo(1);
            await Assert.That(Occurrences(line, queued)).IsEqualTo(1);
            await Assert.That(line).DoesNotContain($", {reason})");
        }

        await Assert.That(Occurrences(new DaemonRestartMarker("1.4.2", "requested", when).Describe(), "requested")).IsEqualTo(1);
    }

    static int Occurrences(string text, string word) {
        var count = 0;
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + word.Length, StringComparison.Ordinal))
            count++;

        return count;
    }

    /// <summary>A bare request, or a reason this build does not know, claims neither wait: a bare restart that is
    /// pending waits for a retry or a manual restart, not for agents.</summary>
    [Test]
    [Arguments("self-detected", true, false)]
    [Arguments("turn-boundary", true, false)]
    [Arguments("when-idle", false, true)]
    [Arguments("requested", false, false)]
    [Arguments("from-a-newer-daemon", false, false)]
    public async Task A_marker_claims_only_the_wait_its_reason_names(string reason, bool turns, bool noAgents) {
        var marker = new DaemonRestartMarker("v1", reason, DateTimeOffset.UnixEpoch);

        await Assert.That(marker.WaitsForTurns).IsEqualTo(turns);
        await Assert.That(marker.WaitsForNoAgents).IsEqualTo(noAgents);
    }

    [Test]
    public async Task TryRead_returns_null_when_absent() {
        using var daemons = new TempDaemonStore();

        await Assert.That(DaemonRestartMarker.TryRead(daemons.Store, "nope")).IsNull();
    }

    [Test]
    public async Task EnumerateNames_includes_marker_only_entry() {
        using var daemons = new TempDaemonStore();
        File.WriteAllText(daemons.Store.RestartPendingPath("orphan"), "{}");

        await Assert.That(daemons.Store.EnumerateNames()).Contains("orphan");
    }
}
