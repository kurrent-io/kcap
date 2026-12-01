using System.Diagnostics;
using System.Globalization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Skills;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli;

/// <summary>
/// kcap's config hook (git 2.54+), which an older git ignores. It lives in <see cref="HookFilePath"/>, which the
/// global git config includes; the include line is the user's opt-in, which a refresh never adds. Leaves
/// <c>hook.kcap.enabled</c>, the user's off switch, as it finds it.
/// </summary>
/// <remarks>
/// Not a section in the global config itself: writing one takes several git calls, and a hook removing it between
/// them leaves events without a command, which stops every git add and commit on the machine. The file is replaced
/// whole, and the hook deletes it once kcap's binary is gone.
/// </remarks>
/// <param name="gitTimeout">Caps each git call; a test on a loaded runner passes a longer one.</param>
sealed class GitHookInstaller(UserHome home, Func<string?>? resolveBinaryPath = null, TimeSpan? gitTimeout = null) {
    // Not reference-transaction: when that hook fails, git refuses the commit. post-commit also fires
    // for amend, rebase and cherry-pick, and a merge commit fires only post-merge.
    static readonly string[] Events = ["post-commit", "post-merge"];

    static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);

    const string Section = $"hook.{GitHookProbe.Name}";

    public string HookFilePath => GitHookProbe.FileIn(home);

    public bool Install() => Install(out _);

    /// <param name="changed">Whether this call wrote a file, as opposed to finding the hook current.</param>
    public bool Install(out bool changed) => Apply(optIn: true, out changed);

    /// <summary>
    /// Rewrites the hook file of an install a global config includes, whether the hook deleted it or it runs
    /// another binary, and moves an entry older kcap wrote into the config itself; adds none.
    /// </summary>
    public bool Refresh() => Apply(optIn: false, out _);

    public bool IsInstalled() => GlobalFiles().Any(file => Includes(file) || HasOlderEntry(file));

    bool Apply(bool optIn, out bool changed) {
        changed = false;

        var files    = GlobalFiles().ToList();
        var included = files.Any(Includes);
        var older    = files.Where(HasOlderEntry).ToList();

        // A file nothing includes names a binary nothing runs, which holds an install the app is taking over.
        if (!optIn && !included && older.Count == 0) return DeleteHookFile();

        // The include goes first: git skips one whose file is not there yet.
        if (!included) {
            if (Git(ConfigFile(), "--add", "include.path", HookFilePath) is null) return false;
            changed = true;
        }

        if (ReadHookFile() != Content()) {
            if (!WriteHookFile()) return false;
            changed = true;
        }

        foreach (var file in older) {
            if (!RemoveOlderEntry(file)) return false;
            changed = true;
        }

        return true;
    }

    public bool Remove() {
        // No git reads an entry when none runs, so there is nothing to remove. With a working git, a
        // config it cannot read is a failure.
        if (InstalledGitVersion(gitTimeout) is null) return DeleteHookFile();

        foreach (var file in GlobalFiles()) {
            if (Git(file, "--list") is null) return false;
            if (Includes(file) && Git(file, "--unset-all", "include.path", Exactly(HookFilePath)) is null) return false;
            if (HasOlderEntry(file) && !RemoveOlderEntry(file)) return false;
        }

        return DeleteHookFile();
    }

    // The native binary rather than the npm launcher on PATH, which adds half a second to every commit
    // on the machine.
    string Command() => GitHookProbe.CommandFor(KcapBinaryCommand.Resolve(resolveBinaryPath), HookFilePath);

    // A config value in double quotes, because the command holds ; and #, which otherwise start a comment.
    string Content() =>
        $"# kcap's git hook, rewritten by kcap. Off: git config --global {Section}.enabled false\n"
      + $"[hook \"{GitHookProbe.Name}\"]\n"
      + $"\tcommand = \"{Command().Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")}\"\n"
      + string.Concat(Events.Select(hookEvent => $"\tevent = {hookEvent}\n"));

    string? ReadHookFile() {
        try { return File.ReadAllText(HookFilePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    bool WriteHookFile() {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(HookFilePath)!);
            AtomicFile.Replace(HookFilePath, Content());

            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    bool DeleteHookFile() {
        try {
            File.Delete(HookFilePath);

            return true;
        } catch (DirectoryNotFoundException) {
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    // git matches a value pattern as a POSIX extended regex.
    static string Exactly(string value) =>
        $"^{string.Concat(value.Select(c => @"\.[]()*+?{}|^$".Contains(c) ? $@"\{c}" : c.ToString()))}$";

    // NUL-separated, because a path can hold a newline.
    bool Includes(string file) => Git(file, "--null", "--get-all", "include.path")?.Split('\0').Contains(HookFilePath) == true;

    // Older kcap wrote its whole entry into the global config, with exactly this command; any other hook key there
    // is the user's own.
    bool HasOlderEntry(string file) =>
        Git(file, "--get", $"{Section}.command") is { } command && command.StartsWith('\'') && command.EndsWith("' git-hook", StringComparison.Ordinal);

    // The command only once the events are gone: events left without one stop every git add and commit.
    bool RemoveOlderEntry(string file) {
        Git(file, "--unset-all", $"{Section}.event");

        return Git(file, "--get-all", $"{Section}.event") is null && Git(file, "--unset-all", $"{Section}.command") is not null;
    }

    // Both files git reads as the global config; an install can be in either.
    IEnumerable<string> GlobalFiles() =>
        new[] { Path.Combine(home.Path, ".config", "git", "config"), Path.Combine(home.Path, ".gitconfig") }.Where(File.Exists);

    public string ConfigFilePath => ConfigFile();

    // The file `git config --global` would write: ~/.gitconfig, unless only the XDG file exists.
    string ConfigFile() {
        var dotfile = Path.Combine(home.Path, ".gitconfig");
        var xdg     = Path.Combine(home.Path, ".config", "git", "config");

        return !File.Exists(dotfile) && File.Exists(xdg) ? xdg : dotfile;
    }

    /// <summary>The first git that runs config hooks; an older one ignores the entry without a word.</summary>
    public static readonly Version MinimumGit = new(2, 54);

    /// <summary>The installed git's version, or null when git is missing or its output unreadable.</summary>
    public static Version? InstalledGitVersion(TimeSpan? timeout = null) =>
        RunGit(["--version"], timeout) is { } output ? ParseGitVersion(output) : null;

    /// <summary>Reads <c>git version 2.50.1 (Apple Git-155)</c> and <c>git version 2.54.0.windows.1</c>.</summary>
    public static Version? ParseGitVersion(string output) {
        const string prefix = "git version ";

        if (!output.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var parts = output[prefix.Length..].Split('.', ' ');

        return parts.Length >= 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
                ? new Version(major, minor,
                      parts.Length > 2 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch)
                          ? patch
                          : 0)
                : null;
    }

    // By name, since --global follows $HOME rather than the home kcap was given. Under GIT_CONFIG_GLOBAL
    // git never reads it, and then no watcher relies on the hook.
    string? Git(string file, params string[] arguments) => RunGit(["config", "--file", file, ..arguments], gitTimeout);

    static string? RunGit(string[] arguments, TimeSpan? timeout = null) {
        try {
            var start = new ProcessStartInfo("git") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };

            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            using var git = Process.Start(start);

            if (git is null) return null;

            if (!git.WaitForExit(timeout ?? GitTimeout)) {
                git.Kill();

                return null;
            }

            return git.ExitCode == 0 ? git.StandardOutput.ReadToEnd().TrimEnd() : null;
        } catch {
            return null;
        }
    }
}
