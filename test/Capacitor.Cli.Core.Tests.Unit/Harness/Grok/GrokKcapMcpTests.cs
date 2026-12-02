using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Grok;

public class GrokKcapMcpTests {
    [TempDir] public required TempDir Tmp { get; init; }

    GrokPaths Paths => new(new UserHome(Tmp.Path), Tmp.PathTo(".grok"));

    static IReadOnlyList<string> KcapNames => [.. KcapMcpServers.All.Select(s => s.Name)];

    IReadOnlyList<string>? Disabled() =>
        TomlConfigFile.Read(Paths.ConfigToml) is { } root && root.TryGetValue("disabled_mcp_servers", out var v) && v is TomlArray a
            ? [.. a.Cast<string>()]
            : null;

    [Test]
    public async Task Every_kcap_server_is_turned_off_and_the_users_own_entries_and_keys_stay() {
        Tmp.CreateFile(".grok/config.toml", "disabled_mcp_servers = [\"mine\"]\n\n[cli]\nauto_update = true\n");

        await Assert.That(GrokKcapMcp.Disable(Paths)).IsEqualTo(TomlConfigFile.Outcome.Updated);

        await Assert.That(Disabled()).IsEquivalentTo(["mine", .. KcapNames]);
        await Assert.That(File.ReadAllText(Paths.ConfigToml)).Contains("auto_update = true");
    }

    [Test]
    public async Task A_second_install_changes_nothing() {
        GrokKcapMcp.Disable(Paths);
        var first = File.ReadAllText(Paths.ConfigToml);

        await Assert.That(GrokKcapMcp.Disable(Paths)).IsEqualTo(TomlConfigFile.Outcome.Unchanged);
        await Assert.That(File.ReadAllText(Paths.ConfigToml)).IsEqualTo(first);
    }

    /// <summary>A list naming a kcap server kcap did not add is the user choosing which ones Grok starts.</summary>
    [Test]
    public async Task A_users_own_selection_of_kcap_servers_is_left_alone() {
        Tmp.CreateFile(".grok/config.toml", $"disabled_mcp_servers = [\"{KcapNames[0]}\"]\n");

        await Assert.That(GrokKcapMcp.Disable(Paths)).IsEqualTo(TomlConfigFile.Outcome.Unchanged);
        await Assert.That(Disabled()).IsEquivalentTo([KcapNames[0]]);
    }

    [Test]
    public async Task A_server_the_user_turned_back_on_stays_on() =>
        await Assert.That(GrokKcapMcp.NamesToDisable(["a"], new HashSet<string> { "a", "b" }, ["a", "b", "c"]))
            .IsEquivalentTo(["c"]);

    [Test]
    public async Task Removal_takes_back_only_what_kcap_added() {
        Tmp.CreateFile(".grok/config.toml", "disabled_mcp_servers = [\"mine\"]\n");
        GrokKcapMcp.Disable(Paths);

        await Assert.That(GrokKcapMcp.Restore(Paths)).IsEqualTo(TomlConfigFile.Outcome.Updated);

        await Assert.That(Disabled()).IsEquivalentTo(["mine"]);
        await Assert.That(GrokKcapMcp.Restore(Paths)).IsEqualTo(TomlConfigFile.Outcome.Unchanged);
    }

    [Test]
    public async Task Removal_drops_a_list_kcap_alone_filled() {
        GrokKcapMcp.Disable(Paths);

        GrokKcapMcp.Restore(Paths);

        await Assert.That(Disabled()).IsNull();
    }

    [Test]
    public async Task A_list_of_another_shape_is_never_overwritten() {
        Tmp.CreateFile(".grok/config.toml", "disabled_mcp_servers = \"all\"\n");

        await Assert.That(GrokKcapMcp.Disable(Paths)).IsEqualTo(TomlConfigFile.Outcome.Unchanged);
        await Assert.That(File.ReadAllText(Paths.ConfigToml)).IsEqualTo("disabled_mcp_servers = \"all\"\n");
    }

    [Test]
    public async Task Names_whose_ledger_cannot_be_written_are_taken_back_out() {
        Tmp.CreateFile(".grok/config.toml", "disabled_mcp_servers = [\"mine\"]\n");
        Tmp.CreateDir(".grok/kcap-disabled-mcp-v1.json");

        await Assert.That(GrokKcapMcp.Disable(Paths)).IsEqualTo(TomlConfigFile.Outcome.Failed);
        await Assert.That(Disabled()).IsEquivalentTo(["mine"]);
    }

    [Test]
    public async Task An_unreadable_ledger_fails_removal_and_is_kept() {
        GrokKcapMcp.Disable(Paths);
        var ledger = Tmp.CreateFile(".grok/kcap-disabled-mcp-v1.json", "{");

        await Assert.That(GrokKcapMcp.Restore(Paths)).IsEqualTo(TomlConfigFile.Outcome.Failed);
        await Assert.That(File.Exists(ledger)).IsTrue();
        await Assert.That(Disabled()).IsEquivalentTo(KcapNames);
    }
}
