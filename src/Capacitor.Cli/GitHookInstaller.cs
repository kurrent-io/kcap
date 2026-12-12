using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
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
sealed partial class GitHookInstaller(UserHome home, Func<string?>? resolveBinaryPath = null, TimeSpan? gitTimeout = null) {
    // Not reference-transaction: when that hook fails, git refuses the commit. post-commit also fires
    // for amend, rebase and cherry-pick, and a merge commit fires only post-merge.
    static readonly string[] Events = ["post-commit", "post-merge"];

    static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);

    const string Section = $"hook.{GitHookProbe.Name}";

    public string HookFilePath => GitHookProbe.FileIn(home);

    /// <summary>Whether the profile wants the hook: only an explicit <c>git_hook: false</c> says no.</summary>
    public static bool Wanted(Profile? profile) => profile?.GitHook != false;

    public bool Install() => Install(out _);

    /// <param name="changed">Whether this call wrote a file, as opposed to finding the hook current.</param>
    public bool Install(out bool changed) => Apply(optIn: true, out changed);

    /// <summary>
    /// Rewrites the hook file of an install a global config includes, whether the hook deleted it or it runs
    /// another binary, and moves an entry older kcap wrote into the config itself; adds none.
    /// </summary>
    public bool Refresh() => Apply(optIn: false, out _);

    public bool IsInstalled() => GlobalFiles().Any(file => Includes(file) == true || HasOlderEntry(file) == true);

    /// <summary>The global config files whose <c>include.path</c> names the hook file; empty when git cannot read
    /// them or none does. Named rather than assumed, because the file git would write is not necessarily the one
    /// holding the include.</summary>
    public IReadOnlyList<string> ConfigFilesWithInclude() =>
        [.. GlobalFiles().Where(file => Includes(file) == true)];

    /// <summary>The global config files holding an entry older kcap wrote into the config itself, which has no
    /// include to remove.</summary>
    public IReadOnlyList<string> ConfigFilesWithOlderEntry() =>
        [.. GlobalFiles().Where(file => HasOlderEntry(file) == true)];

    bool Apply(bool optIn, out bool changed) {
        changed = false;

        // With no git on PATH, as in the desktop app's refresh, the global config can be neither read nor written,
        // but the hook file is kcap's own.
        if (!optIn && InstalledGitVersion(gitTimeout) is null)
            return !File.Exists(HookFilePath) || ReadHookFile() == Content() || WriteHookFile();

        var files    = GlobalFiles().ToList();
        var included = files.Select(Includes).ToList();
        var older    = files.Select(HasOlderEntry).ToList();

        // A config git could not read says nothing either way.
        if (included.Contains(null) || older.Contains(null)) return false;

        var olderFiles = files.Where((_, i) => older[i] == true).ToList();
        var isIncluded = included.Contains(true);

        // A file nothing includes is kept current all the same: one naming an old binary holds an install the
        // desktop app is taking over.
        if (!optIn && !isIncluded && olderFiles.Count == 0 && !File.Exists(HookFilePath)) return true;

        // The file goes first, so the include never names one that is missing or not valid.
        if (ReadHookFile() != Content()) {
            if (!WriteHookFile()) return false;
            changed = true;
        }

        if (!isIncluded && (optIn || olderFiles.Count > 0)) {
            if (Git(ConfigFile(), "--add", "include.path", HookFilePath) is null) return false;
            changed = true;
        }

        foreach (var file in olderFiles) {
            if (!RemoveOlderEntry(file)) return false;
            changed = true;
        }

        return true;
    }

    public bool Remove() {
        // No git reads an entry when none runs, so there is nothing to remove. With a working git, a
        // config it cannot read is a failure.
        if (InstalledGitVersion(gitTimeout) is null) return DeleteHookFile();
        if (Scan() is not { } scan) return false;

        var (files, included, older, commands, _) = scan;

        // Events go before the include whose command they run, unless a command of the user's own stays to run them.
        if (!commands.Contains(true) && !files.All(RemoveEvents)) return false;
        if (!files.Where((_, i) => older[i]).All(RemoveOlderEntry)) return false;
        if (!files.Where((_, i) => included[i]).All(file => Git(file, "--unset-all", "include.path", Exactly(HookFilePath)) is not null)) return false;

        return DeleteHookFile();
    }

    /// <summary>The global config files whose kcap event entries <see cref="Remove"/> clears: none while a command
    /// of the user's own stays to run them, and none when git cannot read the config.</summary>
    public IReadOnlyList<string> ConfigFilesWithRemovableEvents() {
        if (InstalledGitVersion(gitTimeout) is null || Scan() is not { } scan) return [];

        var (files, _, _, commands, events) = scan;
        if (commands.Contains(true)) return [];

        return [.. files.Where((_, i) => events[i])];
    }

    // What each global config file holds, once git has read them all; null when it could not read one, which says
    // nothing either way.
    (List<string> Files, bool[] Included, bool[] Older, bool[] Commands, bool[] Events)? Scan() {
        var files = GlobalFiles().ToList();
        if (files.Any(file => Git(file, "--list") is null)) return null;

        if (Known(files.Select(Includes))       is not { } included
         || Known(files.Select(HasOlderEntry)) is not { } older) return null;

        if (Known(files.Select((file, i) => older[i] ? false : HasCommand(file))) is not { } commands
         || Known(files.Select(HasEvent)) is not { } events) return null;

        return (files, included, older, commands, events);
    }

    // A reading git could not take says nothing either way, so one unknown fails them all.
    static bool[]? Known(IEnumerable<bool?> readings) {
        var known = new List<bool>();
        foreach (var reading in readings) {
            if (reading is not { } value) return null;
            known.Add(value);
        }

        return [.. known];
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
            // kcap's own path, written even when nothing includes it, so a link there is replaced, not followed.
            AtomicFile.Replace(HookFilePath, Content(), followLink: false);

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

    // NUL-separated, because a path can hold a newline. Null when git could not read the file.
    bool? Includes(string file) => Read(file, "--null", "--get-all", "include.path") switch {
        (0, var paths) => paths.Split('\0').Contains(HookFilePath),
        (1, _)         => false,
        _              => null,
    };

    // Older kcap wrote its whole entry into the global config, with a command of exactly this form; any other hook
    // key there is the user's own.
    bool? HasOlderEntry(string file) => Read(file, "--get", $"{Section}.command") switch {
        (0, var command) => OlderCommand().Match(command) is { Success: true } match
                         && Path.GetFileName(match.Groups[1].Value.Replace("'\\''", "'")) is "kcap" or "kcap.exe",
        (1, _)           => false,
        _                => null,
    };

    [GeneratedRegex(@"^'((?:[^']|'\\'')*)' git-hook$")]
    private static partial Regex OlderCommand();

    bool? HasCommand(string file) => Read(file, "--get", $"{Section}.command") switch {
        (0, _) => true,
        (1, _) => false,
        _      => null,
    };

    bool? HasEvent(string file) => Read(file, "--get-all", $"{Section}.event") switch {
        (0, _) => true,
        (1, _) => false,
        _      => null,
    };

    // Only the command value older kcap wrote, and only once the events are known gone: events left without a
    // command stop every git add and commit.
    bool RemoveOlderEntry(string file) =>
        RemoveEvents(file)
     && Read(file, "--get", $"{Section}.command") is (0, var command)
     && Git(file, "--unset-all", $"{Section}.command", Exactly(command)) is not null;

    bool RemoveEvents(string file) =>
        Read(file, "--get-all", $"{Section}.event") is (1, _)
     || (Git(file, "--unset-all", $"{Section}.event") is not null && Read(file, "--get-all", $"{Section}.event") is (1, _));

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
    string? Git(string file, params string[] arguments) => Read(file, arguments) is (0, var output) ? output : null;

    // Null when git did not start or ran past its cap; otherwise its exit code, where 1 means a key is not set.
    (int Exit, string Output)? Read(string file, params string[] arguments) => RunGitForExit(["config", "--file", file, ..arguments], gitTimeout);

    static string? RunGit(string[] arguments, TimeSpan? timeout = null) =>
        RunGitForExit(arguments, timeout) is (0, var output) ? output : null;

    static (int Exit, string Output)? RunGitForExit(string[] arguments, TimeSpan? timeout = null) {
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

            return (git.ExitCode, git.StandardOutput.ReadToEnd().TrimEnd());
        } catch {
            return null;
        }
    }
}
