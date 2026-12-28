using System.Reflection;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// Facts about the machine and build a run is happening on, as pure functions over an injected
/// environment — the same seam <see cref="TelemetrySettings"/> uses, so the provider table is
/// testable without mutating the real process environment.
/// </summary>
public static class TelemetryEnvironment {
    const string ReleaseStampKey = "KcapReleaseBuild";

    // Presence-based providers. Jenkins, TeamCity and Azure Pipelines are the load-bearing
    // entries: none of them exports the generic `CI`, so without them a run there is
    // indistinguishable from a human at a terminal.
    static readonly string[] ProviderVariables = [
        "GITHUB_ACTIONS", "GITLAB_CI", "BUILDKITE", "CIRCLECI", "TRAVIS",
        "JENKINS_URL", "TEAMCITY_VERSION", "TF_BUILD", "APPVEYOR",
        "BITBUCKET_BUILD_NUMBER", "CODEBUILD_BUILD_ID", "DRONE", "WOODPECKER_CI",
        "SEMAPHORE", "HEROKU_TEST_RUN_ID", "NETLIFY", "VERCEL",
    ];

    /// <summary>
    /// CI machines are ephemeral and mint a fresh device id per run, so a CI run sends nothing unless
    /// KCAP_TELEMETRY turns it on, and one that does is tagged is_ci.
    /// </summary>
    public static bool IsCi(IReadOnlyDictionary<string, string?> env) {
        // The generic flag is the one tools deliberately set to "false" to opt OUT, so its value
        // is meaningful. Provider variables below are presence-based instead: nothing sets
        // GITHUB_ACTIONS=false to mean "not GitHub Actions".
        if (env.TryGetValue("CI", out var ci) && !string.IsNullOrWhiteSpace(ci) && !IsNegative(ci))
            return true;

        foreach (var name in ProviderVariables) {
            if (env.TryGetValue(name, out var raw) && !string.IsNullOrWhiteSpace(raw))
                return true;
        }

        return false;
    }

    /// <summary>Live resolution against the real environment.</summary>
    public static bool IsCi() => IsCi(ReadEnv());

    /// <summary>Only the release workflow's builds carry the stamp (<c>-p:KcapReleaseBuild=true</c>); any other build,
    /// local, test or a CI artifact, is a dev build.</summary>
    public static bool IsDevBuild(IEnumerable<AssemblyMetadataAttribute> metadata) =>
        !metadata.Any(m => m is { Key: ReleaseStampKey, Value: "true" });

    /// <summary>Whether this kcap is a dev build.</summary>
    public static bool IsDevBuild() =>
        IsDevBuild(typeof(TelemetryEnvironment).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>());

    /// <summary>The version without its <c>+</c> build metadata.</summary>
    public static string AppVersion(string version) {
        var s    = version.Trim();
        var plus = s.IndexOf('+');

        return plus >= 0 ? s[..plus] : s;
    }

    /// <summary>"release" | "prerelease" | "other" for a version that is blank or unknown. The build metadata goes first:
    /// it may itself contain a hyphen.</summary>
    public static string BuildChannel(string version) => AppVersion(version) switch {
        "" or "unknown" => "other",
        var v           => v.Contains('-') ? "prerelease" : "release",
    };

    static IReadOnlyDictionary<string, string?> ReadEnv() {
        var env = new Dictionary<string, string?>(ProviderVariables.Length + 1) {
            ["CI"] = Environment.GetEnvironmentVariable("CI"),
        };

        foreach (var name in ProviderVariables)
            env[name] = Environment.GetEnvironmentVariable(name);

        return env;
    }

    static bool IsNegative(string raw) =>
        raw.Trim().ToLowerInvariant() is "false" or "0" or "no" or "off";
}
