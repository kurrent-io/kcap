using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Tests.Unit.Capture;

static class RecordingBudgetStall {
    // Partway through a line's redaction, with the reading that starts its budget behind it.
    const int MidRedaction = 3;

    /// <summary>A redaction clock under which every line a recording pass encodes after <paramref name="before"/> runs out
    /// of its budget.</summary>
    public static StallingRedactionClock After(params IEnumerable<string> before) {
        var clock = new StallingRedactionClock();
        clock.StallFromReading(before.Sum(ReadingsOf) + MidRedaction, TranscriptCapture.RecordingBudget + TimeSpan.FromSeconds(1));

        return clock;
    }

    static int ReadingsOf(string line) {
        var clock = new StallingRedactionClock();
        TranscriptCapture.EncodeRecorded(line, clock);

        return clock.Readings;
    }
}
