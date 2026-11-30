using Capacitor.Models.Transcripts.ContextLog;

namespace Capacitor.Models.Transcripts.Tests.Unit.ContextLog;

public class ModelFamiliesTests {
    [Test]
    [Arguments("claude", "claude-opus-4-5-20251101", "claude/claude-opus-4-5")]
    [Arguments("claude", "claude-sonnet-4-6[1m]", "claude/claude-sonnet-4-6")]
    [Arguments("codex", "gpt-5.1-codex", "codex/gpt-5.1-codex")]
    [Arguments("codex", null, "codex/unknown")]
    [Arguments("codex", " ", "codex/unknown")]
    public async Task Of_cuts_the_suffix_and_the_date(string vendor, string? model, string expected) {
        await Assert.That(ModelFamilies.Of(vendor, model)).IsEqualTo(expected);
    }
}
