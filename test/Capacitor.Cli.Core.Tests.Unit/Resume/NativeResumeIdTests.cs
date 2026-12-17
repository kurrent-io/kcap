using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Resume;

namespace Capacitor.Cli.Core.Tests.Unit.Resume;

public class NativeResumeIdTests {
    const string Dashless = "0123456789abcdef0123456789abcdef";
    const string Dashed   = "01234567-89ab-cdef-0123-456789abcdef";

    [TempDir] public required TempDir Tmp { get; init; }

    HarnessRegistry Harnesses => HarnessRegistry.AtDefaults(new(Tmp.Path), TestBinaries.None);

    [Test]
    [Arguments("claude", Dashless, Dashed)]
    [Arguments("claude", Dashed, Dashed)]
    [Arguments("codex", Dashless, Dashed)]
    [Arguments("Codex", Dashed, Dashed)]
    [Arguments("claude", "not-a-guid", null)]
    [Arguments("codex", "sess-1", null)]
    [Arguments("cursor", "sess-1", "sess-1")]
    [Arguments("copilot", Dashless, Dashed)]
    [Arguments("opencode", "ses_abc", "ses_abc")]
    [Arguments("cursor", "senc1abcdefghijklmnopqrstuvwxyz2", null)]
    [Arguments("gemini", "sess-1", null)]
    [Arguments("grok", "sess-1", null)]
    [Arguments("pi", Dashless, null)]
    [Arguments("muse", Dashless, null)]
    [Arguments("antigravity", Dashless, null)]
    [Arguments("claude", "", null)]
    [Arguments("", Dashless, null)]
    public async Task Derives_the_vendors_resume_id(string vendor, string sessionId, string? expected) =>
        await Assert.That(NativeResumeId.For(vendor, sessionId, Harnesses)).IsEqualTo(expected);

    /// <summary>Kiro opens an empty session for an id it does not know, so only an id its store holds is given, in the
    /// form that store uses. A KAS session the server lists by UUID is refused: reloaded, it would be recorded under
    /// its <c>sess_</c> id, as a second session.</summary>
    [Test]
    public async Task A_kiro_session_resumes_by_the_id_its_own_store_holds() {
        const string kas = $"sess_{Dashed}";
        const string cli = "89abcdef-0123-4567-89ab-cdef01234567";
        Tmp.CreateDir($".kiro/sessions/3cf6183eec465fec/{kas}");
        Tmp.CreateDir(".kiro/sessions/cli");
        Tmp.CreateFile($".kiro/sessions/cli/{cli}.jsonl", "{}");

        string? Resume(string id) => NativeResumeId.For("kiro", id, Harnesses);

        await Assert.That(Resume(SessionIds.ServerToken(kas))).IsEqualTo(kas);
        await Assert.That(Resume(kas)).IsEqualTo(kas);
        await Assert.That(Resume(Guid.Parse(cli).ToString("N"))).IsEqualTo(cli);
        await Assert.That(Resume(Dashless)).IsNull();
        await Assert.That(Resume(SessionIds.ServerToken("sess_gone"))).IsNull();
        await Assert.That(Resume(Guid.Empty.ToString("N"))).IsNull();
    }
}
