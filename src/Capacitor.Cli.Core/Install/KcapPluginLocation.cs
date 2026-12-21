namespace Capacitor.Cli.Core.Install;

/// <summary>Where the agent plugin that ships with a <c>kcap</c> binary lives, for each way kcap is installed.</summary>
public static class KcapPluginLocation {
    public static string? ForExecutable(string? exePath, string? overrideDir = null) {
        // Absolute, because the agent it is handed to resolves a relative path from its own directory.
        if (!string.IsNullOrWhiteSpace(overrideDir) && Directory.Exists(overrideDir)) {
            return Path.GetFullPath(overrideDir);
        }

        if (exePath is null) return null;

        // A snap's plugin is found through `current`, so the registration survives the snap's later refreshes.
        exePath = SnapLayout.Stabilize(exePath, File.Exists);

        // Through `current`, so the Claude plugin registration follows a script-install update.
        if (ScriptInstallLayout.FromBinary(exePath, File.Exists) is { } script) {
            var stablePlugin = Path.Combine(script.Current, "kcap");

            if (Directory.Exists(stablePlugin))
                return stablePlugin;
        }

        var exeDir = Path.GetDirectoryName(exePath);

        if (exeDir is null) return null;

        var bundlePluginPath = Path.GetFullPath(Path.Combine(exeDir, "..", "Resources", "kcap"));
        if (Directory.Exists(bundlePluginPath)) return bundlePluginPath;

        // The Windows app ships the plugin beside kcap.exe; on Unix this name is the binary itself.
        var siblingPluginPath = Path.Combine(exeDir, "kcap");
        if (Directory.Exists(siblingPluginPath)) return siblingPluginPath;

        // npm optional dependencies: <wrapper>/node_modules/@kurrent/<platform>/bin/kcap.
        var optDepsPluginPath = Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "..", "kcap"));

        if (Directory.Exists(optDepsPluginPath))
            return optDepsPluginPath;

        var npmPluginPath = Path.GetFullPath(Path.Combine(exeDir, "..", "..", "kcap", "kcap"));

        if (Directory.Exists(npmPluginPath))
            return npmPluginPath;

        var wrapperPluginPath = Path.GetFullPath(Path.Combine(exeDir, "..", "kcap"));

        if (Directory.Exists(wrapperPluginPath))
            return wrapperPluginPath;

        var repoPlugin = Path.GetFullPath(Path.Combine(exeDir, "..", "..", "kcap"));

        return Directory.Exists(repoPlugin) ? repoPlugin : null;
    }
}
