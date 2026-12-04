using System.Text;

namespace Capacitor.Cli.Core.Http;

/// <summary>The bearer token npm itself sends a request: the user config's <c>//host/path/:_authToken</c> entry
/// with the longest path covering the request's URL, its last assignment winning and its <c>${VAR}</c> references
/// expanded, sent only over https.</summary>
public static class NpmrcAuthToken {
    const string Suffix = ":_authToken";

    /// <summary>Reads the file npm reads: <c>npm_config_userconfig</c> when set, its <c>${VAR}</c> references expanded
    /// and a leading <c>~/</c> under the home, otherwise <c>~/.npmrc</c>.</summary>
    public static string? Read(Uri request, UserHome home, Func<string, string?> env) {
        var setting = Named(env("npm_config_userconfig")) ?? Named(env("NPM_CONFIG_USERCONFIG"));
        var path    = setting is null ? Path.Combine(home.Path, ".npmrc") : Expand(setting, env);
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Length >= 2 && path[0] == '~' && path[1] is '/' or '\\') path = Path.Combine(home.Path, path[2..]);

        try {
            return Find(request, File.ReadAllText(path), env);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>None over plain http, which carries it in the clear, through any proxy even to this machine.</summary>
    public static string? Find(Uri request, string npmrc, Func<string, string?> env) {
        if (request.Scheme != Uri.UriSchemeHttps) return null;

        var target = AsDirectory($"//{request.Authority}{request.AbsolutePath}");
        var scopes = new Dictionary<string, string>();

        foreach (var raw in npmrc.Split('\n')) {
            var line   = raw.Trim();
            var equals = line.IndexOf('=');
            if (equals < 0 || line[0] is ';' or '#') continue;

            // npm expands ${VAR} in keys as in values.
            var key = Expand(line[..equals].Trim(), env);
            if (key is null || !key.StartsWith("//", StringComparison.Ordinal) || !key.EndsWith(Suffix, StringComparison.Ordinal)) continue;

            // npm keeps //host/repo/ and //host/repo apart and tries the slashed one first, the longer key.
            var scope = HostLowered(key[..^Suffix.Length]);
            if (scope.Length <= 2 || scope[2] == '/') continue;
            if (target.StartsWith(scope, StringComparison.Ordinal) && (scope.EndsWith('/') || target[scope.Length] == '/'))
                scopes[scope] = line[(equals + 1)..];
        }

        foreach (var (_, raw) in scopes.OrderByDescending(s => s.Key.Length)) {
            var value = Expand(ValueOf(raw), env);
            // An empty token gives way to a shorter path's, as in npm.
            if (value is not "") return value;
        }

        return null;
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
        return slash < 0 ? scope.ToLowerInvariant() : scope[..slash].ToLowerInvariant() + scope[slash..];
    }

    // As npm's ini parser: a quoted value is taken whole; otherwise an unescaped ; or # starts a comment.
    static string ValueOf(string raw) {
        var value = raw.Trim();
        if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0]) return value[1..^1];

        var unescaped = new StringBuilder();
        for (var i = 0; i < value.Length; i++) {
            if (value[i] is ';' or '#') break;
            if (value[i] == '\\' && i + 1 < value.Length && value[i + 1] is '\\' or ';' or '#') i++;
            unescaped.Append(value[i]);
        }

        return unescaped.ToString().Trim();
    }

    static string? Named(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
