using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Recording;

/// <summary>
/// Whether kcap's git hook files a session's commits. The host says what only it can know: whether the session is
/// claimed, and the kcap binary the hook has to run, which a process other than kcap can't read off its own binary.
/// </summary>
public static class GitHookProbe {
    public const string Name = "kcap";

    static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How the hook runs <paramref name="binary"/>, the end of its command.
    /// </summary>
    public static string InvocationFor(string binary) => $"{PathArgument(binary)} git-hook";

    /// <summary>
    /// The hook's command: it runs <paramref name="binary"/>, or, once that is gone, takes its own section out of
    /// <paramref name="configFile"/> and leaves <paramref name="marker"/>, silently.
    /// </summary>
    /// <remarks>
    /// It must end in the invocation, because git appends <c>"$@"</c> to a shell command. It removes the section only
    /// while that still runs the missing binary, because a git that read the config before an upgrade repointed it
    /// still runs the old command, and leaves the marker only when it removed something. <c>true</c>, not <c>:</c>:
    /// a failed redirection on a special builtin ends sh before <c>exit 0</c>.
    /// </remarks>
    public static string CommandFor(string binary, string configFile, string marker) {
        var config = $"git config --file {PathArgument(configFile)}";

        return $"{GuardFor(binary)} || {{ case $({config} --get hook.{Name}.command) in *{Quoted(InvocationFor(binary))}) "
             + $"{config} --remove-section hook.{Name} && true > {PathArgument(marker)};; esac; exit 0; }} 2>/dev/null; exec {InvocationFor(binary)}";
    }

    /// <summary>
    /// Whether a hook <paramref name="command"/> runs <paramref name="binary"/>: the one <see cref="CommandFor"/>
    /// builds, or the bare invocation older kcap wrote, which an entry holds until a refresh rewrites it.
    /// </summary>
    public static bool Runs(string? command, string binary) =>
        command == InvocationFor(binary)
     || (command is not null
      && command.StartsWith($"{GuardFor(binary)} || {{", StringComparison.Ordinal)
      && command.EndsWith($"; exec {InvocationFor(binary)}", StringComparison.Ordinal));

    // A bare name is what exec looks up on PATH.
    static string GuardFor(string binary) =>
        Path.IsPathRooted(binary) ? $"[ -f {PathArgument(binary)} ]" : $"command -v {PathArgument(binary)} >/dev/null";

    // Git for Windows' sh takes forward slashes; anywhere else a backslash is part of the name.
    static string PathArgument(string path) => Quoted(OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path);

    static string Quoted(string text) => $"'{text.Replace("'", "'\\''")}'";

    /// <summary>
    /// Whether <c>git hook list</c> output names kcap's hook, enabled.
    /// </summary>
    public static bool ListedIn(string? hookList) =>
        hookList?.Split('\n').Any(hook => hook.Trim() == Name) == true;

    /// <summary>
    /// The <see cref="CommitObservation"/> a recorder starts with.
    /// </summary>
    /// <param name="isClaimed">Whether a live agent process runs the session, so the git hook files its commits.</param>
    /// <param name="binary">The kcap binary the hook entry has to run.</param>
    public static async Task<CommitObservation> ObservationAsync(
            ConfigRoot config, string sessionId, string? agentId, string? cwd, Func<SessionId, bool> isClaimed, string binary, TimeProvider time, CommandRunner? run = null) {
        if (!await CoversAsync(sessionId, cwd, isClaimed, binary, time, run)) return new CommitObservation.Uncovered();

        return agentId is null ? new CommitObservation.Covered(SessionCommits.Of(config, SessionId.Parse(sessionId)!)) : new CommitObservation.Subagent();
    }

    /// <inheritdoc cref="ObservationAsync"/>
    public static async Task<bool> CoversAsync(string sessionId, string? cwd, Func<SessionId, bool> isClaimed, string binary, TimeProvider time, CommandRunner? run = null) =>
        SessionId.Parse(sessionId) is { } session
     && isClaimed(session)
     && await RunsInAsync(cwd ?? "", binary, run ?? RepositoryDetection.DefaultRunner(time));

    // Listed means git runs config hooks and the entry is enabled. The command must also run this
    // binary: an entry left by a moved or removed kcap is listed, files nothing, and would still
    // stop the server reading commits from the transcript.
    static async Task<bool> RunsInAsync(string dir, string binary, CommandRunner run) =>
        ListedIn(await run("git", "hook list post-commit", dir, GitTimeout))
     && Runs(await run("git", $"config --get hook.{Name}.command", dir, GitTimeout), binary);
}
