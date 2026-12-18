using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Writes and removes kcap's Kiro Crew hook, in the form its path names. A <c>.sh</c> script is what Crew
/// imports on macOS and Linux: an absolute path to an executable file with no arguments, its event taken
/// from the <c># event:</c> header. Windows has no <c>/bin/sh</c>, so there it is a <c>.json</c> hook file,
/// whose command documents Crew runs through <c>cmd /c</c> on every KAS turn.
/// </summary>
public static class KiroCrewHookInstaller {
    /// <summary><see cref="Unowned"/>: a script of that name exists and kcap did not write it, so it is left alone.</summary>
    public enum Outcome { Unchanged, Written, Removed, Unowned, Failed }

    /// <summary>Identifies a script as kcap's, so kcap never overwrites or deletes a user's own hook.</summary>
    const string LegacyOwnershipLine = "# kcap: records Kiro Crew sessions in Kurrent Capacitor. Remove with: kcap plugin remove --kiro";
    const string Ownership     = "kcap: records Kiro Crew sessions in kcap. Remove with: kcap plugin remove --kiro";
    const string OwnershipLine = "# " + Ownership;

    /// <summary>Records that kcap installed the hook, so a refresh can tell a Crew installed since from
    /// a hook the user deleted. Crew reads only <c>*.sh</c> and <c>*.json</c>, so it ignores this file.</summary>
    const string InstalledMarker = ".kcap-crew-hook";

    /// <summary>
    /// The script body. Crew launches <c>kiro-cli</c> with its own PATH rather than the user's shell
    /// PATH, so <paramref name="kcapDir"/> (where <c>kcap</c> resolved at install) is the fallback. It
    /// is single-quoted, so the shell reads it as data.
    /// </summary>
    public static string Render(string? kcapDir) {
        var fallback = string.IsNullOrEmpty(kcapDir)
            ? ""
            : $"command -v kcap >/dev/null 2>&1 || PATH={ShellQuote(kcapDir)}:\"$PATH\"\n";

        return "#!/bin/sh\n"
             + "# event: agentSpawn\n"
             + OwnershipLine + "\n"
             + fallback
             + "exec kcap hook --kiro --event agentSpawn\n";
    }

    /// <summary>The Windows hook file. <c>cmd</c> resolves the extensionless path to <c>kcap.exe</c> or
    /// npm's <c>kcap.cmd</c>; <paramref name="kcapDir"/> is quoted because a profile path can hold a space.
    /// <c>cmd</c> expands <c>%NAME%</c> even inside quotes, so a directory holding <c>%</c> is left to PATH.</summary>
    public static string RenderHookFile(string? kcapDir) {
        var kcap = string.IsNullOrEmpty(kcapDir) || kcapDir.Contains('%') ? "kcap" : $"\"{kcapDir.TrimEnd('\\', '/')}\\kcap\"";

        var file = new JsonObject {
            ["hooks"] = new JsonArray(new JsonObject {
                ["name"]        = "kcap",
                ["description"] = Ownership,
                ["trigger"]     = "SessionStart",
                ["action"]      = new JsonObject { ["type"] = "command", ["command"] = $"{kcap} hook --kiro --event agentSpawn" },
            }),
        };

        return Encoding.UTF8.GetString(JsonFileStyle.New.Serialize(file));
    }

    static bool IsHookFile(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether kcap installed the script here and the user has since deleted it.</summary>
    public static bool WasRemoved(string scriptPath) =>
        File.Exists(MarkerFor(scriptPath)) && !File.Exists(scriptPath);

    public static bool IsInstalled(string scriptPath) {
        try {
            if (!File.Exists(scriptPath)) return false;
            var body = File.ReadAllText(scriptPath);
            return body.Contains(Ownership, StringComparison.Ordinal)
                || body.Contains(LegacyOwnershipLine, StringComparison.Ordinal);
        } catch {
            return false;
        }
    }

    public static Outcome Install(string scriptPath, string? kcapDir) {
        var body = IsHookFile(scriptPath) ? RenderHookFile(kcapDir) : Render(kcapDir);

        try {
            if (File.Exists(scriptPath)) {
                if (!IsInstalled(scriptPath)) return Outcome.Unowned;

                if (File.ReadAllText(scriptPath) == body) {
                    EnsureExecutable(scriptPath);
                    File.WriteAllText(MarkerFor(scriptPath), "");

                    return Outcome.Unchanged;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
            File.WriteAllText(scriptPath, body);
            EnsureExecutable(scriptPath);
            File.WriteAllText(MarkerFor(scriptPath), "");

            return Outcome.Written;
        } catch {
            return Outcome.Failed;
        }
    }

    public static Outcome Remove(string scriptPath) {
        try {
            if (File.Exists(MarkerFor(scriptPath))) File.Delete(MarkerFor(scriptPath));

            if (!File.Exists(scriptPath) || !IsInstalled(scriptPath)) return Outcome.Unchanged;

            File.Delete(scriptPath);

            return Outcome.Removed;
        } catch {
            return Outcome.Failed;
        }
    }

    static string MarkerFor(string scriptPath) => Path.Combine(Path.GetDirectoryName(scriptPath)!, InstalledMarker);

    static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    static void EnsureExecutable(string scriptPath) {
        if (OperatingSystem.IsWindows() || IsHookFile(scriptPath)) return;

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        if (File.GetUnixFileMode(scriptPath) != mode) File.SetUnixFileMode(scriptPath, mode);
    }
}
