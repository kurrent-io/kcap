using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Recording;

/// <summary>
/// Whether kcap's git hook files a session's commits. The host says what only it can know: whether the session is
/// claimed, and the kcap invocation the hook has to run, which a process other than kcap can't read off its own binary.
/// </summary>
public static class GitHookProbe {
    public const string Name = "kcap";

    static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How the hook runs <paramref name="binary"/>, the end of its command.
    /// </summary>
    public static string InvocationFor(string binary) => $"{Quote(binary)} git-hook";

    /// <summary>
    /// The hook's command: it runs <paramref name="binary"/>, or, once that is gone, takes its own section out of
    /// <paramref name="configFile"/> and leaves <paramref name="marker"/>, silently.
    /// </summary>
    /// <remarks>
    /// It must end in the invocation, because git appends <c>"$@"</c> to a shell command. The section goes before
    /// the marker is written, so a refresh landing between the two finds neither.
    /// </remarks>
    public static string CommandFor(string binary, string configFile, string marker) =>
        $"[ -f {Quote(binary)} ] || {{ git config --file {Quote(configFile)} --remove-section hook.{Name}; : > {Quote(marker)}; exit 0; }} 2>/dev/null; exec {InvocationFor(binary)}";

    // git runs the command through sh: single-quoted, with forward slashes for Git for Windows.
    static string Quote(string path) => $"'{path.Replace('\\', '/').Replace("'", "'\\''")}'";

    /// <summary>
    /// Whether <c>git hook list</c> output names kcap's hook, enabled.
    /// </summary>
    public static bool ListedIn(string? hookList) =>
        hookList?.Split('\n').Any(hook => hook.Trim() == Name) == true;

    /// <summary>
    /// The <see cref="CommitObservation"/> a recorder starts with.
    /// </summary>
    /// <param name="isClaimed">Whether a live agent process runs the session, so the git hook files its commits.</param>
    /// <param name="invocation">How the hook entry has to run kcap, from <see cref="InvocationFor"/>.</param>
    public static async Task<CommitObservation> ObservationAsync(
            ConfigRoot config, string sessionId, string? agentId, string? cwd, Func<SessionId, bool> isClaimed, string invocation, TimeProvider time, CommandRunner? run = null) {
        if (!await CoversAsync(sessionId, cwd, isClaimed, invocation, time, run)) return new CommitObservation.Uncovered();

        return agentId is null ? new CommitObservation.Covered(SessionCommits.Of(config, SessionId.Parse(sessionId)!)) : new CommitObservation.Subagent();
    }

    /// <inheritdoc cref="ObservationAsync"/>
    public static async Task<bool> CoversAsync(string sessionId, string? cwd, Func<SessionId, bool> isClaimed, string invocation, TimeProvider time, CommandRunner? run = null) =>
        SessionId.Parse(sessionId) is { } session
     && isClaimed(session)
     && await RunsInAsync(cwd ?? "", invocation, run ?? RepositoryDetection.DefaultRunner(time));

    // Listed means git runs config hooks and the entry is enabled. The command must also run this
    // binary: an entry left by a moved or removed kcap is listed, files nothing, and would still
    // stop the server reading commits from the transcript.
    static async Task<bool> RunsInAsync(string dir, string invocation, CommandRunner run) =>
        ListedIn(await run("git", "hook list post-commit", dir, GitTimeout))
     && (await run("git", $"config --get hook.{Name}.command", dir, GitTimeout))?.EndsWith(invocation, StringComparison.Ordinal) == true;
}
