using System.Text.Json.Nodes;
using Capacitor.Cli.Harness.Claude;

namespace Capacitor.Cli.Tests.Unit.Harness.Claude;

public class ClaudeSessionEnvTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static string Hook(string eventName, string sessionId) =>
        new JsonObject { ["hook_event_name"] = eventName, ["session_id"] = sessionId }.ToJsonString();

    [Test]
    public async Task Session_start_appends_a_dashless_export_ending_in_a_bare_lf() {
        var envFile = Tmp.CreateFile("env.sh", "export EXISTING=1\n");

        ClaudeSessionEnv.Persist(Hook("SessionStart", "9dc27753-7645-4e46-91ec-c2d69973c152"), envFile, posixShell: true, TextWriter.Null);

        await Assert.That(File.ReadAllText(envFile))
            .IsEqualTo("export EXISTING=1\nexport KCAP_SESSION_ID=9dc2775376454e4691ecc2d69973c152\n");
    }

    /// Claude runs our commands in PowerShell when it has no Bash, which cannot source an `export`
    /// line: the id has to be set the way that shell reads it.
    [Test]
    public async Task Session_start_writes_the_powershell_form_when_the_shell_is_not_posix() {
        var envFile = Tmp.CreateFile("env.ps1", "");

        ClaudeSessionEnv.Persist(Hook("SessionStart", "abc"), envFile, posixShell: false, TextWriter.Null);

        await Assert.That(File.ReadAllText(envFile)).IsEqualTo("$env:KCAP_SESSION_ID='abc'\n");
    }

    /// <summary>Another hook can leave the file without a final LF; the line must not join it in either form.</summary>
    [Test]
    [Arguments(true, "export EXISTING=1\nexport KCAP_SESSION_ID=abc\n")]
    [Arguments(false, "export EXISTING=1\n$env:KCAP_SESSION_ID='abc'\n")]
    public async Task Starts_the_line_on_its_own_after_an_unterminated_one(bool posixShell, string expected) {
        var envFile = Tmp.CreateFile("env", "export EXISTING=1");

        ClaudeSessionEnv.Persist(Hook("SessionStart", "abc"), envFile, posixShell, TextWriter.Null);

        await Assert.That(File.ReadAllText(envFile)).IsEqualTo(expected);
    }

    [Test]
    public async Task Other_events_leave_the_file_alone() {
        var envFile = Tmp.PathTo("env.sh");

        ClaudeSessionEnv.Persist(Hook("UserPromptSubmit", "abc"), envFile, posixShell: true, TextWriter.Null);

        await Assert.That(File.Exists(envFile)).IsFalse();
    }

    /// <summary>The file is sourced by a shell, so an id that is not a plain name never reaches it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_session_id_carrying_shell_syntax_is_not_written(bool posixShell) {
        var envFile = Tmp.PathTo("env.sh");

        ClaudeSessionEnv.Persist(Hook("SessionStart", "abc'; rm -rf ~; '"), envFile, posixShell, TextWriter.Null);

        await Assert.That(File.Exists(envFile)).IsFalse();
    }

    [Test]
    public async Task Without_an_env_file_nothing_happens() {
        await using var stderr = new StringWriter();

        ClaudeSessionEnv.Persist(Hook("SessionStart", "abc"), null, posixShell: true, stderr);
        ClaudeSessionEnv.Persist("not json", Tmp.PathTo("env.sh"), posixShell: true, stderr);

        await Assert.That(File.Exists(Tmp.PathTo("env.sh"))).IsFalse();
        await Assert.That(stderr.ToString()).IsEqualTo("");
    }

    [Test]
    public async Task An_env_file_it_cannot_append_to_is_reported() {
        var envFile = Tmp.PathTo("missing", "env.sh");
        await using var stderr = new StringWriter();

        ClaudeSessionEnv.Persist(Hook("SessionStart", "abc"), envFile, posixShell: true, stderr);

        await Assert.That(stderr.ToString()).Contains(envFile);
    }
}
