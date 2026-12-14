using System.Runtime.Versioning;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.App.Platform.Windows;

/// <summary>
/// Puts this install's CLI folder on the user PATH when Velopack first runs a copy it installed. Nothing else
/// in the install path writes that entry: onboarding's link and the once-ever shim offer are both skippable,
/// and a user who skips them has no <c>kcap</c> in any terminal, which every agent hook running a bare
/// <c>kcap</c> then fails. <see cref="WindowsUninstallCleanup"/> removes the same entry, so the two stay
/// symmetric.
/// </summary>
internal static class InstallPathEntry {
    /// <param name="appDirectory">The install's own directory, where <c>kcap-desktop.exe</c> sits.</param>
    /// <param name="installer">Test seam; production writes the user PATH.</param>
    /// <param name="warn">Where a refusal goes. The entry is worth having, never worth a failed install.</param>
    [SupportedOSPlatform("windows")]
    internal static void Add(string appDirectory, WindowsUserPathInstaller? installer = null, Action<string>? warn = null) {
        installer ??= new WindowsUserPathInstaller(new WindowsUserPathStore(), new WindowsPathProbe());

        var cli = Path.Combine(BundleLayout.CliDirectory(appDirectory), CliResolver.BundledCliFileName);
        if (!installer.AddToPath(cli, out var error)) (warn ?? Console.Error.WriteLine)($"could not put {cli} on PATH: {error}");
    }
}
