using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

/// <summary>Every kcap the daemon spawns is the CLI beside it when one ships there, and otherwise the bare <c>kcap</c> on
/// PATH (<c>DaemonConfig.CapacitorPath</c> falls back on a null): each install layout the daemon runs from resolves to
/// one or the other, never to a path that does not exist.</summary>
public class KcapBinaryCommandSiblingTests {
    static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";

    static string Root(params string[] parts) => Path.Combine([OperatingSystem.IsWindows() ? @"C:\" : "/", .. parts]);

    // The macOS app bundle and the Windows install both ship kcap beside kcap-daemon (assemble-app-bundle.sh, the
    // Velopack current/bin directory the service enrolls); a Linux dev container mounts a daemon-only publish; a
    // framework-dependent daemon runs under the dotnet host.
    public static IEnumerable<Func<(string Layout, string ProcessPath, string[] Files, string? Expected)>> Layouts() {
        var bundle = Root("Applications", "kcap.app", "Contents", "MacOS");
        yield return () => ("app bundle", Path.Combine(bundle, "kcap-daemon" + Exe),
            [Path.Combine(bundle, "kcap" + Exe)], Path.Combine(bundle, "kcap" + Exe));

        var windows = Root("Users", "me", "AppData", "Local", "kcap", "current", "bin");
        yield return () => ("windows install", Path.Combine(windows, "kcap-daemon" + Exe),
            [Path.Combine(windows, "kcap" + Exe)], Path.Combine(windows, "kcap" + Exe));

        yield return () => ("daemon-only container", Root("opt", "kcap", "kcap-daemon" + Exe), [], null);
        yield return () => ("dotnet host", Root("usr", "share", "dotnet", "dotnet" + Exe), [], null);
        yield return () => ("kcap itself", Root("usr", "local", "bin", "kcap" + Exe), [], Root("usr", "local", "bin", "kcap" + Exe));
        yield return () => ("no process path", "", [], null);
    }

    [Test]
    [MethodDataSource(nameof(Layouts))]
    public async Task Each_layout_resolves_to_the_kcap_it_ships_or_to_none(
            string layout, string processPath, string[] files, string? expected) {
        var resolved = KcapBinaryCommand.ResolveCliSibling(processPath, files.Contains);

        await Assert.That(resolved).IsEqualTo(expected);
    }
}
