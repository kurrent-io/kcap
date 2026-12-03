using System.Text;

namespace Capacitor.Cli.Core.Http;

/// <summary>The bearer token npm itself sends a request: the user config's <c>//host/path/:_authToken</c> entry
/// with the longest path covering the request's URL, its <c>${VAR}</c> references expanded, sent over https or to this machine.</summary>
public static class NpmrcAuthToken {
    const string Suffix = ":_authToken";

    /// <summary>Reads the file npm reads: <c>npm_config_userconfig</c> when set, otherwise <c>~/.npmrc</c>.</summary>
    public static string? Read(Uri request, UserHome home, Func<string, string?> env) {
        var path = Named(env("npm_config_userconfig")) ?? Named(env("NPM_CONFIG_USERCONFIG")) ?? Path.Combine(home.Path, ".npmrc");

        try {
            return Find(request, File.ReadAllText(path), env);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>None over http except to this machine, where nothing on the network can read it.</summary>
    public static string? Find(Uri request, string npmrc, Func<string, string?> env) {
        if (request.Scheme != Uri.UriSchemeHttps && !(request.Scheme == Uri.UriSchemeHttp && request.IsLoopback)) return null;

        var    target  = AsDirectory($"//{request.Authority}{request.AbsolutePath}");
        string? token  = null;
        var    matched = -1;

        foreach (var raw in npmrc.Split('\n')) {
            var line   = raw.Trim();
            var equals = line.IndexOf('=');
            if (equals < 0 || line[0] is ';' or '#') continue;

            var key = line[..equals].Trim();
            if (!key.StartsWith("//", StringComparison.Ordinal) || !key.EndsWith(Suffix, StringComparison.Ordinal)) continue;

            var scope = HostLowered(AsDirectory(key[..^Suffix.Length]));
            if (scope.Length <= matched || !target.StartsWith(scope, StringComparison.Ordinal)) continue;

            // An empty token gives way to a shorter path's, as in npm.
            var value = Expand(Unquote(line[(equals + 1)..].Trim()), env);
            if (value is "") continue;

            token   = value;
            matched = scope.Length;
        }

        return token;
    }

    // An unset ${VAR} stops npm with an error, so it yields no token here; ${VAR?} reads as empty.
    static string? Expand(string value, Func<string, string?> env) {
        var expanded = new StringBuilder();
        var at       = 0;

        while (value.IndexOf("${", at, StringComparison.Ordinal) is var start and >= 0 && value.IndexOf('}', start) is var end and >= 0) {
            var name     = value[(start + 2)..end];
            var optional = name.EndsWith('?');
            var resolved = env(optional ? name[..^1] : name);
            if (resolved is null && !optional) return null;

            expanded.Append(value, at, start - at).Append(resolved);
            at = end + 1;
        }

        return expanded.Append(value, at, value.Length - at).ToString();
    }

    static string AsDirectory(string path) => path.EndsWith('/') ? path : path + "/";

    // Hosts compare in any case; paths do not.
    static string HostLowered(string scope) {
        var slash = scope.IndexOf('/', 2);
        return scope[..slash].ToLowerInvariant() + scope[slash..];
    }

    static string Unquote(string value) =>
        value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1] : value;

    static string? Named(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
