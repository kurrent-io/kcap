using Capacitor.Cli.Core.Harness.Kiro;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

public class KiroPathsTests {
    static KiroPaths Under(string home, string? kiroHome = null) => new(new(home), kiroHome);

    // Asserts the sibling relationships rather than the composed strings, so they hold however the
    // config root resolved (KIRO_HOME formatting included, e.g. a trailing separator).
    [Test]
    public async Task Settings_mcp_json_is_a_sibling_of_cli_json() {
        var paths = Under("/fake/home");

        await Assert.That(Path.GetFileName(paths.SettingsMcpJson)).IsEqualTo("mcp.json");
        await Assert.That(Path.GetDirectoryName(paths.SettingsMcpJson))
            .IsEqualTo(Path.GetDirectoryName(paths.SettingsFile));
    }

    // This is the kcap-owned Kiro skills dir — NOT the agent-agnostic ~/.agents/skills.
    [Test]
    public async Task Skills_dir_is_a_sibling_of_agents_under_the_kiro_root() {
        var paths = Under("/fake/home");

        await Assert.That(Path.GetFileName(paths.SkillsDir)).IsEqualTo("skills");
        await Assert.That(Path.GetDirectoryName(paths.SkillsDir))
            .IsEqualTo(Path.GetDirectoryName(paths.AgentsDir));
    }

    [Test]
    public async Task Kiro_home_override_replaces_the_config_root() {
        await Assert.That(Under("/h", "/custom/kiro").ConfigRoot).IsEqualTo("/custom/kiro");
        await Assert.That(Under("/h").ConfigRoot).IsEqualTo(Path.Combine("/h", ".kiro"));
    }

    [Test]
    public async Task A_session_kas_holds_is_read_from_its_kas_log() {
        using var tmp = new TempDir();
        var id  = Guid.Parse("5f76193c-b84c-4a21-b059-444bf6baf0da");
        var dir = tmp.CreateDir(".kiro", "sessions", "3cf6183eec465fec", $"sess_{id:D}");

        await Assert.That(Under(tmp.Path).TranscriptPath(id)).IsEqualTo(dir.PathTo("messages.jsonl"));
    }

    [Test]
    public async Task Any_other_session_is_read_from_its_kiro_cli_log() {
        using var tmp = new TempDir();
        var id    = Guid.Parse("b25e53e4-ad33-413d-b74f-d212165b1dfb");
        var paths = Under(tmp.Path);

        await Assert.That(paths.TranscriptPath(id)).IsEqualTo(paths.SessionJsonl(id.ToString("D")));
    }
}
