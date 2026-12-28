using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// A hosted Claude session's capture gate, as the daemon can tell it at launch. The gate runs in the session's hook, on
/// the session's working directory, under the daemon's own profile and the active one. Path lists settle exactly. A
/// repository list is matched against the keys the checkout's git config gives, which the hook matches too, and against
/// every key the hook's repository detection could come back with: its cache, under either spelling of the directory,
/// the remote git reports, the remote the config holds, and the repository's local identity. Where those disagree, the
/// hook decides.
/// </summary>
internal static class HookCaptureGate {
    static readonly TimeSpan GitWait = TimeSpan.FromSeconds(2);

    public static async Task<CaptureVerdict> VerdictAsync(
            string? cwd, Profile? own, Profile? active, UserHome home, ConfigRoot config, CommandRunner run, TimeProvider time) {
        if (!AgentCaptureScope.Configured(own) && !AgentCaptureScope.Configured(active)) return CaptureVerdict.InScope;
        if (string.IsNullOrWhiteSpace(cwd)) return CaptureVerdict.LeftToHook;

        Task<Detectable>? detectable = null;
        Task<Detectable> Detect() => detectable ??= DetectableAsync(cwd, config, run, time);

        var first = await ForProfileAsync(cwd, own, home, config, Detect);
        if (first == CaptureVerdict.OutOfScope) return first;

        var second = await ForProfileAsync(cwd, active, home, config, Detect);

        return second == CaptureVerdict.InScope ? first : second;
    }

    static async Task<CaptureVerdict> ForProfileAsync(string cwd, Profile? profile, UserHome home, ConfigRoot config, Func<Task<Detectable>> detect) {
        if (profile is null || !AgentCaptureScope.Configured(profile)) return CaptureVerdict.InScope;
        if (PathExclusion.IsOutOfScope(cwd, profile.AllowedPaths, profile.ExcludedPaths, home)) return CaptureVerdict.OutOfScope;

        var allowed  = profile.AllowedRepos is { Length: > 0 } allow ? allow : null;
        var excluded = profile.ExcludedRepos is { Length: > 0 } deny ? deny : null;

        if (allowed is null && excluded is null) return CaptureVerdict.InScope;

        var verdict = CaptureVerdict.InScope;

        if (excluded is not null) {
            var spelled = Spellings(cwd).Select(spelling => GitRepoKey.ExclusionKeys(spelling, config)).ToArray();

            // Whichever spelling the hook reports, it matches these.
            if (spelled.Aggregate((a, b) => [.. a.Intersect(b, StringComparer.Ordinal)]).Any(key => RepoScope.Names(excluded, key)))
                return CaptureVerdict.OutOfScope;

            var detected = await detect();

            if (!detected.Complete || spelled.SelectMany(keys => keys).Concat(detected.Keys).Any(key => RepoScope.Names(excluded, key)))
                verdict = CaptureVerdict.LeftToHook;
        }

        // The hook's session-start body names no repository, so its allowlist also matches the key the config gives.
        if (allowed is not null && !(GitRepoKey.ForCheckout(cwd) is { } remote && RepoScope.Names(allowed, remote))) {
            var detected = await detect();

            if (detected.Complete && !detected.Keys.Any(key => RepoScope.Names(allowed, key))) return CaptureVerdict.OutOfScope;

            verdict = CaptureVerdict.LeftToHook;
        }

        return verdict;
    }

    /// <summary>Every <c>owner/repo</c> the hook's detection could come back with. Incomplete when git gave no remote in
    /// a checkout: the hook's git may give one this one couldn't, and nothing here can tell which.</summary>
    static async Task<Detectable> DetectableAsync(string cwd, ConfigRoot config, CommandRunner run, TimeProvider time) {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spelling in Spellings(cwd)) {
            if (RepositoryDetection.CachedKey(config, spelling, time) is { } cached) keys.Add(cached);
            if (LocalRepository.Of(config, spelling) is { } local) keys.Add($"{local.Owner}/{local.Name}");
        }

        if (KeyOf(GitRepository.OriginUrl(cwd)) is { } configured) keys.Add(configured);

        var reported = await run("git", "remote get-url origin", cwd, GitWait);
        if (KeyOf(reported) is { } fromGit) keys.Add(fromGit);

        return new Detectable(reported is not null || GitRepository.FindRoot(cwd) is null, keys);
    }

    static string? KeyOf(string? url) => GitUrlParser.ParseRemoteUrl(url) is ({ } owner, { } name) ? $"{owner}/{name}" : null;

    // The hook reports the directory as Claude's process sees it, which can be the resolved path.
    static string[] Spellings(string cwd) => CanonicalPath.Resolve(cwd) is var resolved && resolved != cwd ? [cwd, resolved] : [cwd];

    readonly record struct Detectable(bool Complete, IReadOnlySet<string> Keys);
}
