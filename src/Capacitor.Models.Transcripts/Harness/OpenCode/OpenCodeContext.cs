namespace Capacitor.Models.Transcripts.Harness.OpenCode;

/// Every OpenCode line carries the whole message it describes, so nothing is kept between lines.
public sealed class OpenCodeContext : TranscriptContext {
    public override int? StateVersion => 1;

    public override void RestoreState(IReadOnlyDictionary<string, string> state) {
        foreach (var key in state.Keys) throw ContinuationText.Unknown(key);
    }
}
