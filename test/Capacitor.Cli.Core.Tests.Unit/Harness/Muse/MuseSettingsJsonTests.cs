using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Muse;

public class MuseSettingsJsonTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Register_writes_stdio_optional_entries_under_mcpServers_and_keeps_schema_version() {
        var home = new UserHome(Tmp.Path);
        var path = Tmp.CreateFile("settings.json", """{"schema_version":1,"model":"muse-spark-1.3"}""");

        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, home, () => "/opt/kcap")).IsEqualTo(JsonMcpConfigWriter.Change.Updated);

        var root  = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        var entry = (JsonObject)root["mcpServers"]!["kcap-work"]!;
        await Assert.That(root["schema_version"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(root["model"]!.GetValue<string>()).IsEqualTo("muse-spark-1.3");
        await Assert.That(entry["transport"]!.GetValue<string>()).IsEqualTo("stdio");
        await Assert.That(entry["mode"]!.GetValue<string>()).IsEqualTo("optional");
        await Assert.That(entry["command"]!.GetValue<string>()).IsEqualTo("/opt/kcap");
        await Assert.That(entry["args"]!.AsArray().Select(a => a!.GetValue<string>())).IsEquivalentTo(new[] { "mcp", "--toolsets", "workitems,plans,sessions,review,handoff,analytics" });
        await Assert.That(entry["cwd"]).IsNull();
        await Assert.That(root["mcpServers"]!["kcap-flows"]!["args"]!.AsArray().Select(a => a!.GetValue<string>())).Contains("muse");
        await Assert.That(root.ContainsKey("mcp_servers")).IsFalse();
    }

    /// <summary>Muse refuses a settings.json holding both spellings, so kcap writes into the one it finds.</summary>
    [Test]
    [Arguments("mcpServers", "mcp_servers")]
    [Arguments("mcp_servers", "mcpServers")]
    public async Task Register_writes_into_the_server_block_spelling_the_file_already_uses(string present, string absent) {
        var path = Tmp.CreateFile("settings.json",
            $$"""{"schema_version":1,"{{present}}":{"mine":{"transport":"stdio","command":"x"} } }""");

        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, new UserHome(Tmp.Path))).IsEqualTo(JsonMcpConfigWriter.Change.Updated);

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        await Assert.That(root.ContainsKey(absent)).IsFalse();
        await Assert.That(root[present]!["mine"]).IsNotNull();
        await Assert.That(root[present]!["kcap-work"]).IsNotNull();
    }

    [Test]
    public async Task Register_merges_both_spellings_into_mcpServers_keeping_the_users_entries() {
        var home = new UserHome(Tmp.Path);
        var path = Tmp.CreateFile("settings.json", """
            {"schema_version":1,
             "mcpServers":{"camel":{"command":"a"},"shared":{"command":"from-camel"}},
             "mcp_servers":{"snake":{"command":"b"},"shared":{"command":"from-camel"},"kcap-knowledge":{"transport":"stdio","command":"/gone/kcap","args":["mcp","knowledge"],"mode":"optional"}}}
            """);

        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, home, () => "/opt/kcap")).IsEqualTo(JsonMcpConfigWriter.Change.Updated);

        var root    = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        var servers = root["mcpServers"]!.AsObject();
        await Assert.That(root.ContainsKey("mcp_servers")).IsFalse();
        await Assert.That(servers["camel"]!["command"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(servers["snake"]!["command"]!.GetValue<string>()).IsEqualTo("b");
        await Assert.That(servers["shared"]!["command"]!.GetValue<string>()).IsEqualTo("from-camel");
        await Assert.That(servers["kcap-knowledge"]!["command"]!.GetValue<string>()).IsEqualTo("/opt/kcap");
    }

    /// <summary>Muse loads neither spelling of a file holding both, so one name defined differently in each is left for
    /// the user to settle rather than one definition being dropped.</summary>
    [Test]
    [Arguments("""{"command":"a"}""")]
    [Arguments("null")]
    public async Task Register_leaves_a_file_whose_two_spellings_define_one_server_differently(string camel) {
        var home = new UserHome(Tmp.Path);
        var settings = """{"schema_version":1,"mcpServers":{"shared":""" + camel + """},"mcp_servers":{"shared":{"command":"b"}}}""";
        var path = Tmp.CreateFile("settings.json", settings);

        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, home, () => "/opt/kcap")).IsEqualTo(JsonMcpConfigWriter.Change.Failed);
        await Assert.That(File.ReadAllText(path)).IsEqualTo(settings);
    }

    [Test]
    public async Task Unregister_merges_both_spellings_and_removes_kcaps_entries() {
        var home = new UserHome(Tmp.Path);
        var path = Tmp.CreateFile("settings.json", """{"schema_version":1,"mcpServers":{"mine":{"command":"x"}}}""");
        MuseSettingsJson.RegisterKcapMcpServers(path, home);
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        root["mcp_servers"] = new JsonObject { ["other"] = new JsonObject { ["command"] = "y" } };
        File.WriteAllText(path, root.ToJsonString());

        await Assert.That(MuseSettingsJson.UnregisterKcapMcpServers(path, home)).IsEqualTo(JsonMcpConfigWriter.Change.Updated);

        var after = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        await Assert.That(after.ContainsKey("mcp_servers")).IsFalse();
        await Assert.That(after["mcpServers"]!.AsObject().Select(kv => kv.Key)).IsEquivalentTo(new[] { "mine", "other" });
    }

    [Test]
    public async Task Register_adds_schema_version_to_an_existing_file_without_one_and_keeps_other_members() {
        var path = Tmp.CreateFile("settings.json", """{"model":"muse-spark-1.3","theme":"dark"}""");

        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, new UserHome(Tmp.Path))).IsEqualTo(JsonMcpConfigWriter.Change.Updated);

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        await Assert.That(root["schema_version"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(root["model"]!.GetValue<string>()).IsEqualTo("muse-spark-1.3");
        await Assert.That(root["theme"]!.GetValue<string>()).IsEqualTo("dark");
        await Assert.That(root["mcpServers"]!["kcap-work"]).IsNotNull();
    }

    [Test]
    public async Task Register_on_a_missing_file_creates_schema_version() {
        var path = Tmp.PathTo("settings.json");
        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, new UserHome(Tmp.Path))).IsEqualTo(JsonMcpConfigWriter.Change.Updated);
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        await Assert.That(root["schema_version"]!.GetValue<int>()).IsEqualTo(1);
    }

    [Test]
    public async Task Unregister_preserves_foreign_entries() {
        var home = new UserHome(Tmp.Path);
        var path = Tmp.CreateFile("settings.json", """{"schema_version":1,"mcp_servers":{"mine":{"transport":"stdio","command":"x"}}}""");
        MuseSettingsJson.RegisterKcapMcpServers(path, home);

        await Assert.That(MuseSettingsJson.UnregisterKcapMcpServers(path, home)).IsEqualTo(JsonMcpConfigWriter.Change.Updated);

        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        await Assert.That(root["mcp_servers"]!["mine"]).IsNotNull();
        await Assert.That(root["mcp_servers"]!["kcap-sessions"]).IsNull();
    }

    [Test]
    public async Task Register_refuses_a_malformed_file() {
        var path = Tmp.CreateFile("settings.json", "{not json");
        await Assert.That(MuseSettingsJson.RegisterKcapMcpServers(path, new UserHome(Tmp.Path))).IsEqualTo(JsonMcpConfigWriter.Change.Failed);
        await Assert.That(File.ReadAllText(path)).IsEqualTo("{not json");
    }
}
