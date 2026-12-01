using System.Diagnostics;
using System.Globalization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli;

/// <summary>
/// kcap's config hook (git 2.54+) in the global git config, which an older git ignores. Leaves
/// <c>hook.kcap.enabled</c>, the user's off switch, as it finds it. Once its binary is gone the hook
/// takes its own entry out and leaves <see cref="RemovedMarkerPath"/>, so that a refresh puts back only
/// what the hook removed, never what the user did.
/// </summary>
/// <param name="gitTimeout">Caps each git call; a test on a loaded runner passes a longer one.</param>
sealed class GitHookInstaller(UserHome home, Func<string?>? resolveBinaryPath = null, TimeSpan? gitTimeout = null) {
    // Not reference-transaction: when that hook fails, git refuses the commit. post-commit also fires
    // for amend, rebase and cherry-pick, and a merge commit fires only post-merge.
    static readonly string[] Events = ["post-commit", "post-merge"];

    static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);

    const string Section = $"hook.{GitHookProbe.Name}";

    public bool Install() => Install(out _);

    /// <param name="changed">Whether this call wrote the config, as opposed to finding it current.</param>
    public bool Install(out bool changed) => Apply(install: true, out changed);

    /// <summary>
    /// Repoints an entry already there at this binary, or puts back one the hook removed, and adds none otherwise.
    /// </summary>
    /// <returns>False only when a write failed, which keeps the marker for the next refresh.</returns>
    public bool Refresh() => Apply(install: false, out _);

    // The marker goes before the entry is read: a hook removing the entry after that leaves a new one.
    bool Apply(bool install, out bool changed) {
        var removed = TakeRemovalMarker();
        var entry   = Entry();

        changed = entry != Expected() && (install || removed || entry is not null);

        if (!changed || Write()) return true;

        if (removed) LeaveRemovalMarker();

        return false;
    }

    public bool Remove() {
        // No git reads an entry when none runs, so there is nothing to remove. With a working git, a
        // config it cannot read is a failure: --remove-section on a missing section fails the same way.
        if (!File.Exists(ConfigFile()) || InstalledGitVersion(gitTimeout) is null) return ForgetRemoval();
        if (Git("--list") is null) return false;

        return (Entry() is null || Git("--remove-section", Section) is not null) && ForgetRemoval();
    }

    // A move, so that a marker the hook leaves between looking and deleting is never deleted unseen.
    bool TakeRemovalMarker() {
        var taken = $"{RemovedMarkerPath}.{Environment.ProcessId}";

        try {
            File.Move(RemovedMarkerPath, taken, overwrite: true);
            File.Delete(taken);

            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    void LeaveRemovalMarker() {
        try { File.WriteAllBytes(RemovedMarkerPath, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    bool ForgetRemoval() {
        try { File.Delete(RemovedMarkerPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        return true;
    }

    public bool IsInstalled() => Entry() is not null;

    // The native binary rather than the npm launcher on PATH, which adds half a second to every commit
    // on the machine.
    string Command() => GitHookProbe.CommandFor(KcapBinaryCommand.Resolve(resolveBinaryPath), ConfigFile(), RemovedMarkerPath);

    /// <summary>
    /// Left by the hook when it took its own entry out. Beside the global git config's home, not under
    /// <c>KCAP_CONFIG_DIR</c>, because that config belongs to the home.
    /// </summary>
    public string RemovedMarkerPath => Path.Combine(home.Path, ".config", "kcap", "git-hook-removed");

    string Expected() =>
        string.Join('\n', [$"{Section}.command {Command()}", ..Events.Select(hookEvent => $"{Section}.event {hookEvent}")]);

    string? Entry() => Git("--get-regexp", $@"^hook\.{GitHookProbe.Name}\.(command|event)$");

    // Several calls, and a hook whose binary an upgrade is replacing can take the section out between them. Events
    // left without a command stop every git add and commit on the machine, so the result is checked, and a write
    // that never comes out whole leaves no events at all.
    bool Write() {
        const string events = $"{Section}.event";

        for (var attempt = 0; attempt < 3; attempt++) {
            // Fails on a first install, when there is nothing to unset yet.
            Git("--unset-all", events);

            if (Git($"{Section}.command", Command()) is null || !Events.All(hookEvent => Git("--add", events, hookEvent) is not null)) break;
            if (Entry() == Expected()) return true;
        }

        Git("--unset-all", events);

        return false;
    }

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
    string? Git(params string[] arguments) => RunGit(["config", "--file", ConfigFile(), ..arguments], gitTimeout);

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
