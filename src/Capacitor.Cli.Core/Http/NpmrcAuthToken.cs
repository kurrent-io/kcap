using System.Text;

namespace Capacitor.Cli.Core.Http;

/// <summary>The bearer token npm itself sends a registry: the user config's <c>//host/path/:_authToken</c> entry
/// with the longest path covering the registry, its <c>${VAR}</c> references expanded.</summary>
public static class NpmrcAuthToken {
    const string Suffix = ":_authToken";

    /// <summary>Reads the file npm reads: <c>npm_config_userconfig</c> when set, otherwise <c>~/.npmrc</c>.</summary>
    public static string? Read(Uri registry, UserHome home, Func<string, string?> env) {
        var path = Named(env("npm_config_userconfig")) ?? Named(env("NPM_CONFIG_USERCONFIG")) ?? Path.Combine(home.Path, ".npmrc");

        try {
            return Find(registry, File.ReadAllText(path), env);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    public static string? Find(Uri registry, string npmrc, Func<string, string?> env) {
        var    target  = $"//{registry.Authority}{registry.AbsolutePath.TrimEnd('/')}/";
        string? token  = null;
        var    matched = -1;

        foreach (var raw in npmrc.Split('\n')) {
            var line   = raw.Trim();
            var equals = line.IndexOf('=');
            if (equals < 0 || line[0] is ';' or '#') continue;

            var key = line[..equals].Trim();
            if (!key.StartsWith("//", StringComparison.Ordinal) || !key.EndsWith(Suffix, StringComparison.Ordinal)) continue;

            var scope = key[..^Suffix.Length].TrimEnd('/') + "/";
            if (scope.Length <= matched || !target.StartsWith(scope, StringComparison.OrdinalIgnoreCase)) continue;

            token   = Expand(Unquote(line[(equals + 1)..].Trim()), env);
            matched = scope.Length;
        }

        return string.IsNullOrEmpty(token) ? null : token;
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

    static string Unquote(string value) =>
        value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1] : value;

    static string? Named(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
