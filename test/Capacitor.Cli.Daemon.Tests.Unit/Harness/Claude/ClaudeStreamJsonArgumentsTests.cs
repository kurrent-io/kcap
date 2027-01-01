using Capacitor.Cli.Daemon.Harness.Claude;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

public class ClaudeStreamJsonArgumentsTests {
    static string ValueAfter(IReadOnlyList<string> args, string flag) => args[args.ToList().IndexOf(flag) + 1];

    [Test]
    public async Task A_plain_launch_speaks_stream_json_and_carries_no_session_or_prompt() {
        var args = ClaudeStreamJsonArguments.Build(null, null, null, null, null);

        await Assert.That(args.Contains("--input-format")).IsTrue();
        await Assert.That(ValueAfter(args, "--input-format")).IsEqualTo("stream-json");
        await Assert.That(ValueAfter(args, "--permission-prompt-tool")).IsEqualTo("stdio");
        await Assert.That(args.Contains("--resume")).IsFalse();
        await Assert.That(args.Contains("--session-id")).IsFalse();
        await Assert.That(args.Contains("--permission-mode")).IsFalse();
        await Assert.That(args.Contains("--")).IsFalse();
    }

    [Test]
    public async Task A_dashless_resume_id_is_written_back_dashed() {
        var args = ClaudeStreamJsonArguments.Build("0a8fd1a844ca4f2683c103a128ef1aa6", null, null, null, null);

        await Assert.That(ValueAfter(args, "--resume")).IsEqualTo("0a8fd1a8-44ca-4f26-83c1-03a128ef1aa6");
    }

    [Test]
    public async Task A_resume_takes_precedence_over_a_pinned_session_id() {
        var args = ClaudeStreamJsonArguments.Build("0a8fd1a8-44ca-4f26-83c1-03a128ef1aa6", "11111111-2222-3333-4444-555555555555", null, null, null);

        await Assert.That(args.Contains("--session-id")).IsFalse();
        await Assert.That(ValueAfter(args, "--resume")).IsEqualTo("0a8fd1a8-44ca-4f26-83c1-03a128ef1aa6");
    }

    [Test]
    public async Task A_pinned_session_id_is_passed_as_given() {
        var args = ClaudeStreamJsonArguments.Build(null, "11111111-2222-3333-4444-555555555555", null, null, null);

        await Assert.That(ValueAfter(args, "--session-id")).IsEqualTo("11111111-2222-3333-4444-555555555555");
    }

    [Test]
    public async Task Permission_mode_effort_and_model_are_appended_when_set() {
        var args = ClaudeStreamJsonArguments.Build(null, null, "acceptEdits", "high", "claude-sonnet-5-5");

        await Assert.That(ValueAfter(args, "--permission-mode")).IsEqualTo("acceptEdits");
        await Assert.That(ValueAfter(args, "--effort")).IsEqualTo("high");
        await Assert.That(ValueAfter(args, "--model")).IsEqualTo("claude-sonnet-5-5");
    }

    [Test]
    public async Task The_default_model_sentinel_is_never_forwarded() {
        var args = ClaudeStreamJsonArguments.Build(null, null, null, null, "Default");

        await Assert.That(args.Contains("--model")).IsFalse();
    }
}
