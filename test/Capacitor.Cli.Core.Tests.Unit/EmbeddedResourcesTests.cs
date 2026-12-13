using System.Text.RegularExpressions;

namespace Capacitor.Cli.Core.Tests.Unit;

public partial class EmbeddedResourcesTests {
    const string Help = "Usage\r\n#if windows\r\nScheduled Task\r\n#endif\r\n#if unix\r\nLaunchAgent\r\n#endif\r\nSubcommands\r\n";

    [Test]
    [Arguments(true, "Usage\r\nScheduled Task\r\nSubcommands\r\n")]
    [Arguments(false, "Usage\r\nLaunchAgent\r\nSubcommands\r\n")]
    public async Task Help_keeps_only_this_platforms_block_and_drops_the_markers(bool windows, string expected) =>
        await Assert.That(EmbeddedResources.ForPlatform(Help, windows)).IsEqualTo(expected);

    [Test]
    public async Task The_local_help_names_one_platforms_service() {
        var windows = EmbeddedResources.ForPlatform(EmbeddedResources.Load("help-local.txt"), windows: true);
        var unix    = EmbeddedResources.ForPlatform(EmbeddedResources.Load("help-local.txt"), windows: false);

        await Assert.That(windows).Contains("Scheduled Task");
        await Assert.That(windows).DoesNotContain("launchd");
        await Assert.That(unix).Contains("launchd");
        await Assert.That(unix).DoesNotContain("Scheduled Task");
        await Assert.That(windows + unix).DoesNotContain("#if");
    }

    /// <summary>The <c>--purge</c> bullet names the retired-URL record in both of its forms, since the POSIX path
    /// alone tells a Windows reader nothing, and stays inside the column its neighbours already use so a later
    /// edit cannot push a sentence past the line.</summary>
    [Test]
    public async Task The_local_purge_bullet_names_the_retired_url_record_on_every_platform() {
        var lines  = EmbeddedResources.ForPlatform(EmbeddedResources.Load("help-local.txt"), windows: true).Split('\n');
        var first  = Array.FindIndex(lines, line => line.TrimStart().StartsWith("--purge", StringComparison.Ordinal));

        await Assert.That(first).IsGreaterThan(-1);

        var bullet = lines.Skip(first)
            .TakeWhile((line, index) => index == 0
                                     || (line.TrimStart().Length > 0 && !line.TrimStart().StartsWith("--", StringComparison.Ordinal)))
            .ToArray();

        await Assert.That(bullet.Length).IsGreaterThan(1);
        await Assert.That(string.Join('\n', bullet)).Contains("~/.config/kcap/local-retired.json");
        await Assert.That(string.Join('\n', bullet)).Contains(@"%USERPROFILE%\.config\kcap\local-retired.json");

        foreach (var line in bullet) await Assert.That(line.Length).IsLessThanOrEqualTo(108).Because(line);
    }

    /// <summary>A count of kcap MCP servers goes stale with every server added, so no help text states one.</summary>
    [Test]
    public async Task No_help_text_counts_the_kcap_MCP_servers() {
        const string prefix = "Capacitor.Cli.Core.Resources.";

        var helps = typeof(EmbeddedResources).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix + "help-", StringComparison.Ordinal) && n.EndsWith(".txt", StringComparison.Ordinal))
            .Select(n => n[prefix.Length..])
            .ToList();

        await Assert.That(helps).Contains("help-plugin.txt");

        foreach (var name in helps)
            await Assert.That(ServerCount().Match(EmbeddedResources.Load(name)).Value).IsEmpty().Because(name);
    }

    [GeneratedRegex(@"\b(\d+|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)\s+kcap\s+MCP\s+servers\b", RegexOptions.IgnoreCase)]
    private static partial Regex ServerCount();
}
