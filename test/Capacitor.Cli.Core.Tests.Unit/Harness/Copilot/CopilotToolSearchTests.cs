using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Copilot;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Copilot;

public class CopilotToolSearchTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Turns_it_on_in_a_missing_file() {
        var path = Tmp.PathTo("settings.json");

        await Assert.That(CopilotToolSearch.Enable(path)).IsEqualTo(SettingsEdit.Changed);
        await Assert.That(File.ReadAllText(path)).Contains("\"toolSearch\": true");
    }

    /// <summary>A value the user set, either way, is theirs: a refresh after <c>copilot config toolSearch false</c>
    /// must not turn it back on.</summary>
    [Test]
    [Arguments("""{"toolSearch":false}""")]
    [Arguments("""{"toolSearch":true}""")]
    public async Task Leaves_a_value_the_user_set(string content) {
        var path = Tmp.CreateFile("settings.json", content);

        await Assert.That(CopilotToolSearch.Enable(path)).IsEqualTo(SettingsEdit.Unchanged);
        await Assert.That(File.ReadAllText(path)).IsEqualTo(content);
    }

    [Test]
    public async Task Refuses_a_file_it_cannot_parse() {
        const string content = "// mine\n{\"banner\":\"never\"}";
        var path = Tmp.CreateFile("settings.json", content);

        await Assert.That(CopilotToolSearch.Enable(path)).IsEqualTo(SettingsEdit.Malformed);
        await Assert.That(File.ReadAllText(path)).IsEqualTo(content);
    }

    [Test]
    public async Task Marks_the_value_only_when_it_writes_it() {
        var written = Tmp.PathTo("written", "settings.json");
        var users   = Tmp.CreateFile(["users", "settings.json"], """{"toolSearch":true}""");

        CopilotToolSearch.Enable(written);
        CopilotToolSearch.Enable(users);

        await Assert.That(File.Exists(CopilotToolSearch.MarkerPath(written))).IsTrue();
        await Assert.That(File.Exists(CopilotToolSearch.MarkerPath(users))).IsFalse();
    }

    /// <summary>Once the user turns off a value kcap set, a <c>true</c> they set again later is theirs, so remove
    /// must not take it out.</summary>
    [Test]
    public async Task A_refresh_after_the_user_turned_it_off_drops_the_marker() {
        var path = Tmp.PathTo("settings.json");
        CopilotToolSearch.Enable(path);
        File.WriteAllText(path, """{"toolSearch":false}""");

        CopilotToolSearch.Enable(path);
        File.WriteAllText(path, """{"toolSearch":true}""");

        await Assert.That(File.Exists(CopilotToolSearch.MarkerPath(path))).IsFalse();
        await Assert.That(CopilotToolSearch.Release(path)).IsEqualTo(CopilotToolSearchRelease.LeftOn);
    }

    /// <summary>A directory stands in for a marker that cannot be deleted: a silent miss would let remove take out a
    /// <c>true</c> the user sets later.</summary>
    [Test]
    public async Task A_marker_it_cannot_drop_fails_the_edit() {
        var path = Tmp.CreateFile("settings.json", """{"toolSearch":false}""");
        Tmp.CreateDir(Path.GetFileName(CopilotToolSearch.MarkerPath(path)));

        await Assert.That(CopilotToolSearch.Enable(path)).IsEqualTo(SettingsEdit.Failed);
        await Assert.That(File.ReadAllText(path)).IsEqualTo("""{"toolSearch":false}""");
    }

    [Test]
    public async Task Release_takes_out_a_value_kcap_set_and_keeps_the_rest() {
        var path = Tmp.CreateFile("settings.json", """{"banner":"never"}""");
        CopilotToolSearch.Enable(path);

        await Assert.That(CopilotToolSearch.Release(path)).IsEqualTo(CopilotToolSearchRelease.Reverted);

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        await Assert.That(root.ContainsKey("toolSearch")).IsFalse();
        await Assert.That(root["banner"]!.GetValue<string>()).IsEqualTo("never");
        await Assert.That(File.Exists(CopilotToolSearch.MarkerPath(path))).IsFalse();
    }

    /// <summary>An install from before the marker, or a user who set it, look the same: kcap cannot show it wrote
    /// the value, so it stays and remove names it.</summary>
    [Test]
    public async Task Release_leaves_on_a_value_kcap_did_not_mark() {
        const string content = """{"toolSearch":true}""";
        var path = Tmp.CreateFile("settings.json", content);

        await Assert.That(CopilotToolSearch.Release(path)).IsEqualTo(CopilotToolSearchRelease.LeftOn);
        await Assert.That(File.ReadAllText(path)).IsEqualTo(content);
    }

    [Test]
    public async Task Release_leaves_a_value_the_user_changed_and_drops_the_marker() {
        var path = Tmp.PathTo("settings.json");
        CopilotToolSearch.Enable(path);
        Tmp.CreateFile("settings.json", """{"toolSearch":false}""");

        await Assert.That(CopilotToolSearch.Release(path)).IsEqualTo(CopilotToolSearchRelease.NotSet);
        await Assert.That(File.ReadAllText(path)).IsEqualTo("""{"toolSearch":false}""");
        await Assert.That(File.Exists(CopilotToolSearch.MarkerPath(path))).IsFalse();
    }

    [Test]
    public async Task Release_keeps_the_marker_when_it_cannot_parse_the_file() {
        var path = Tmp.PathTo("settings.json");
        CopilotToolSearch.Enable(path);
        Tmp.CreateFile("settings.json", "{ not json");

        await Assert.That(CopilotToolSearch.Release(path)).IsEqualTo(CopilotToolSearchRelease.Failed);
        await Assert.That(File.Exists(CopilotToolSearch.MarkerPath(path))).IsTrue();
    }

    [Test]
    public async Task Release_of_nothing_set_is_a_no_op() {
        var path = Tmp.PathTo("settings.json");

        await Assert.That(CopilotToolSearch.Release(path)).IsEqualTo(CopilotToolSearchRelease.NotSet);
        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    [Arguments("""{"toolSearch":false}""", true)]
    [Arguments("""{"toolSearch":true}""", false)]
    [Arguments("""{"toolSearch":"no"}""", false)]
    [Arguments("{}", false)]
    [Arguments("not json", false)]
    public async Task Reads_off_only_from_an_explicit_false(string content, bool off) {
        var path = Tmp.CreateFile("settings.json", content);

        await Assert.That(CopilotToolSearch.IsTurnedOff(path)).IsEqualTo(off);
    }
}
