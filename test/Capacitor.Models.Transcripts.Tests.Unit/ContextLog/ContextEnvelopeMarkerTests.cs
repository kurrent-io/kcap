using Capacitor.Models.Transcripts.ContextLog;

namespace Capacitor.Models.Transcripts.Tests.Unit.ContextLog;

public class ContextEnvelopeMarkerTests {
    [Test]
    public async Task Opens_is_true_for_the_line_after_leading_whitespace() {
        await Assert.That(ContextEnvelopeMarker.Opens(ContextEnvelopeMarker.Line + "\nbody")).IsTrue();
        await Assert.That(ContextEnvelopeMarker.Opens("  \n" + ContextEnvelopeMarker.Line)).IsTrue();
    }

    [Test]
    [Arguments("he said [kcap: context from the shared conversation follows] once")]
    [Arguments(null)]
    [Arguments("  ")]
    public async Task Opens_is_false_unless_the_text_starts_with_the_line(string? text) {
        await Assert.That(ContextEnvelopeMarker.Opens(text)).IsFalse();
    }

    [Test]
    public async Task A_coded_failure_reason_matches_only_its_own_code() {
        await Assert.That(ContextLaunchFailureCodes.Is("context_seed_unavailable: no tier", ContextLaunchFailureCodes.SeedUnavailable)).IsTrue();
        await Assert.That(ContextLaunchFailureCodes.Is("context_seed_unavailable_x", ContextLaunchFailureCodes.SeedUnavailable)).IsFalse();
        await Assert.That(ContextLaunchFailureCodes.Is(null, ContextLaunchFailureCodes.SeedUnavailable)).IsFalse();
    }
}
