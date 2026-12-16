using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Acp;

/// <summary>The repository a hosted session runs in: the origin of its worktree's main checkout, and the
/// branch the worktree has out. A repository whose origin names no owner is named by its
/// <see cref="LocalRepository"/> identity and has no remote URL.</summary>
public readonly record struct HostedSessionRepository(string Owner, string Name, string? RemoteUrl, string? Branch) {
    /// <summary>Null outside a repository.</summary>
    /// <param name="localIdentity">The <see cref="LocalRepository"/> identity of a directory, asked only when
    /// the origin names no owner.</param>
    public static HostedSessionRepository? Read(string? cwd, Func<string, (string Owner, string Name)?> localIdentity) {
        // The shared git directory holds the config for a main checkout, every linked worktree of it,
        // and a submodule, whose own lives under the superproject's .git/modules/.
        if (string.IsNullOrEmpty(cwd) || GitRepository.ResolveCommonDir(cwd) is not { } commonDir) return null;

        var url = GitRemoteReader.ReadOriginUrlFromConfig(Path.Combine(commonDir, "config"));

        var (owner, name) = GitUrlParser.ParseRemoteUrl(url);
        if (!string.IsNullOrEmpty(owner) && !string.IsNullOrEmpty(name))
            return new HostedSessionRepository(owner, name, WithoutCredentials(url), GitRepository.CurrentBranch(cwd));

        return localIdentity(cwd) is { } local
            ? new HostedSessionRepository(local.Owner, local.Name, null, GitRepository.CurrentBranch(cwd))
            : null;
    }

    /// <summary>An http(s) origin can carry a token as its userinfo, and the URL goes to the server.</summary>
    internal static string? WithoutCredentials(string? url) {
        if (url is null) return null;

        var scheme = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
                   : url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7
                   : -1;
        if (scheme < 0) return url;

        var end       = url.AsSpan(scheme).IndexOfAny('/', '?', '#');
        var authority = end < 0 ? url.Length - scheme : end;
        var at        = url.LastIndexOf('@', scheme + authority - 1, authority);

        return at < 0 ? url : string.Concat(url.AsSpan(0, scheme), url.AsSpan(at + 1));
    }
}
