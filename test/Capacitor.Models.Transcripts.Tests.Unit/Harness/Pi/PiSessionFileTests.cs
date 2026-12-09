using Capacitor.Models.Transcripts.Harness.Pi;

namespace Capacitor.Models.Transcripts.Tests.Unit.Harness.Pi;

public class PiSessionFileTests {
    [Test]
    [Arguments(@"C:\Users\me\.pi\agent\sessions\--C--work--\2026-12-08T20-08-25-503Z_01a25745-8c9e-7206-ae4a-440927aaf096.jsonl", "01a257458c9e7206ae4a440927aaf096")]
    [Arguments("/home/me/.pi/agent/sessions/--work--/2026-12-08T20-08-25-503Z_01a25745-8c9e-7206-ae4a-440927aaf096.jsonl", "01a257458c9e7206ae4a440927aaf096")]
    [Arguments("01a25745-8c9e-7206-ae4a-440927aaf096.jsonl", "01a257458c9e7206ae4a440927aaf096")]
    [Arguments("/home/me/sessions_01a25745-8c9e-7206-ae4a-440927aaf096/notes.jsonl", null)]
    [Arguments("/home/me/session.jsonl", null)]
    public async Task A_session_file_is_named_after_its_session(string path, string? expected) =>
        await Assert.That(PiSessionFile.SessionIdOf(path)).IsEqualTo(expected);
}
