using Capacitor.Cli.Daemon.Harness.MistralVibe;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.MistralVibe;

public class MistralVibeCommandOutcomeTests {
    const string Session = "43556837-5370-f44a-5a5d-c290406ac0da";

    [TempDir] public required TempDir Tmp { get; init; }

    static string Settled(string id, string output) =>
        $$"""{"type":"projection_delta","sequence":2,"payload":{"delta":[{"op":"replace_entry","id":"{{id}}","entry":{"type":"effect","id":"{{id}}","generationStatus":"completed","detail":{"kind":"tool","toolName":"file_system.bash","input":{} },"state":{"status":"completed","output":{{output}}} } }]} }""";

    static string Exited(int code) => $$"""{"type":"success","structured_content":{"returncode":{{code}},"stdout":"","stderr":""} }""";

    const string LongFailure = """{"type":"success","content":[{"type":"text","text":"<truncated-output>\n{\n  \"returncode\": 3,\n  \"stdout\": \"1\"\n}\n</truncated-output>"}]}""";

    bool Failed(string id) => MistralVibeCommandOutcome.Failed(Tmp.Path, Session, id);

    [Test]
    public async Task The_exit_code_vibe_stored_tells_whether_a_command_failed() {
        Tmp.CreateFile($"{Session}/journal/1.jsonl", new[] {
            Settled("effect-ok", Exited(0)), Settled("effect-bad", Exited(2)), Settled("effect-long", LongFailure),
        });

        await Assert.That(Failed("effect-ok")).IsFalse();
        await Assert.That(Failed("effect-bad")).IsTrue();
        await Assert.That(Failed("effect-long")).IsTrue();
    }

    /// <summary>Vibe starts an empty journal each time it publishes, which can land between the command's end and this read.</summary>
    [Test]
    public async Task A_command_in_the_journal_before_the_newest_is_found() {
        Tmp.CreateFile($"{Session}/journal/9.jsonl", new[] { Settled("effect-bad", Exited(1)) });
        Tmp.CreateFile($"{Session}/journal/10.jsonl", "");

        await Assert.That(Failed("effect-bad")).IsTrue();
    }

    /// <summary>The read runs between two ACP updates, so a long session must not make it read the whole journal.</summary>
    [Test]
    public async Task A_command_at_the_end_of_a_long_journal_is_found() {
        Tmp.CreateFile($"{Session}/journal/1.jsonl", new[] { new string('x', 3_000_000), Settled("effect-bad", Exited(1)) });

        await Assert.That(Failed("effect-bad")).IsTrue();
    }

    [Test]
    [Arguments("../43556837-5370-f44a-5a5d-c290406ac0da")]
    [Arguments("no-such-session")]
    [Arguments("")]
    public async Task A_session_with_no_store_reads_as_no_failure(string session) {
        await Assert.That(MistralVibeCommandOutcome.Failed(Tmp.Path, session, "effect-bad")).IsFalse();
    }
}
