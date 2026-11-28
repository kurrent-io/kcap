namespace Capacitor.Cli.Harness.Antigravity;

/// <summary>
/// The three environment variables that put a daemon-hosted agy on Google Cloud credentials (ADC)
/// instead of its own sign-in, and how the CLI completes them when it stamps a daemon spawn's
/// environment — a <c>daemon service install</c> unit and a direct <c>daemon start</c> / <c>-d</c>
/// alike. A hosted launch redirects HOME, so ADC's well-known location is invisible to the child and
/// the credential path has to be explicit.
///
/// <para>Deriving belongs to whichever CLI the operator runs, never to the daemon, which goes looking
/// for a credential nowhere. The daemon hands the flag to agy turns only: <c>AGY_ADC_AUTH=1</c> in any
/// other process disables agy's own hook capture there.</para>
/// </summary>
static class AntigravityAdcTrio {
    internal const string ProjectKey     = "GOOGLE_CLOUD_PROJECT";
    internal const string FlagKey        = "AGY_ADC_AUTH";
    internal const string CredentialsKey = "GOOGLE_APPLICATION_CREDENTIALS";

    /// <summary>agy reads the flag as the literal <c>1</c>; anything else leaves it on interactive
    /// OAuth. Reported as <c>AGY_ADC_AUTH=1</c> so a captured <c>0</c> names its own remedy.</summary>
    const string FlagEnabled = "1";

    /// <summary>The ADC well-known path inside gcloud's configuration directory
    /// (<see cref="Services.GcloudConfig.ConfigDir(Core.UserHome)"/>), only when the file is actually
    /// there — deriving the path without the file would bake a broken half-configuration. Never
    /// throws.</summary>
    public static string? ExistingCredentialsPath(string? gcloudConfigDir) {
        if (gcloudConfigDir is null) return null;

        try {
            var path = Path.Combine(gcloudConfigDir, "application_default_credentials.json");

            return File.Exists(path) ? path : null;
        } catch {
            return null;
        }
    }

    /// <summary>Whether a hosted agy reaches its own sign-in under the private home a launch gives it.
    /// macOS keeps it in the login keychain, which the launch links into that home; Windows keeps it in
    /// Credential Manager, which the home does not move.</summary>
    public static bool SignInReachable => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    /// <summary>Whether a daemon spawn completes the trio from gcloud's own state. Unasked only where a
    /// hosted agy cannot reach its own sign-in. Elsewhere the flag would turn agy away from that sign-in,
    /// so only an operator who exported the flag has the rest filled in.</summary>
    public static bool Derives(bool signInReachable, string? exportedFlag) =>
        !signInReachable || exportedFlag == FlagEnabled;

    /// <summary>Fills whatever the operator's shell left silent. Exported values always win —
    /// derivation completes a configuration, it never argues with one. The canonical project spelling
    /// is derived even when <c>GOOGLE_CLOUD_PROJECT_ID</c> is exported: that alternate is a Gemini
    /// affordance, and agy reads only the canonical key.</summary>
    public static void Complete(
            IDictionary<string, string> env, string? credentialsPath, string? gcloudProject) {
        if (!env.ContainsKey(CredentialsKey) && !string.IsNullOrEmpty(credentialsPath))
            env[CredentialsKey] = credentialsPath;

        // The flag rides the credential: without a reachable ADC file, AGY_ADC_AUTH=1 is a broken
        // half-configuration (agy fails auth outright).
        if (env.ContainsKey(CredentialsKey) && !env.ContainsKey(FlagKey))
            env[FlagKey] = FlagEnabled;

        CompleteProject(env, gcloudProject);
    }

    /// <summary>The project leg alone, for a spawn that leaves agy on its own sign-in. The active gcloud
    /// project is not a credential, and hosted Gemini needs it as much as agy does.</summary>
    public static void CompleteProject(IDictionary<string, string> env, string? gcloudProject) {
        if (!env.ContainsKey(ProjectKey) && !string.IsNullOrEmpty(gcloudProject))
            env[ProjectKey] = gcloudProject;
    }

    /// <summary>The ADC file's <c>quota_project_id</c> when it names a project other than the
    /// environment's <c>GOOGLE_CLOUD_PROJECT</c>, else null. agy bills that quota project and ignores
    /// <c>GOOGLE_CLOUD_PROJECT</c> and <c>GOOGLE_CLOUD_QUOTA_PROJECT</c> for it, so a complete trio
    /// still fails every prompt with a 403 when the quota project has no billing. Only that one field
    /// is read; never throws.</summary>
    public static string? MismatchedQuotaProject(IReadOnlyDictionary<string, string> env) {
        if (!env.TryGetValue(CredentialsKey, out var path) || !env.TryGetValue(ProjectKey, out var project))
            return null;

        try {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));

            return doc.RootElement.TryGetProperty("quota_project_id", out var quota)
                && quota.ValueKind == System.Text.Json.JsonValueKind.String
                && quota.GetString() is { Length: > 0 } quotaProject
                && quotaProject != project.Trim()
                    ? quotaProject
                    : null;
        } catch {
            return null;
        }
    }

    /// <summary>How to point the unit's credentials at <paramref name="project"/>. gcloud's
    /// <c>set-quota-project</c> rewrites only gcloud's own ADC file, so a credentials file the operator
    /// exported elsewhere has to be edited instead.</summary>
    public static string QuotaProjectRemedy(string credentialsPath, string? gcloudAdcPath, string project) =>
        gcloudAdcPath is not null && Path.GetFullPath(credentialsPath) == Path.GetFullPath(gcloudAdcPath)
            ? $"run `gcloud auth application-default set-quota-project {project}`"
            : $"set \"quota_project_id\" to \"{project}\" in {credentialsPath}";

    /// <summary>The trio's state in a built environment, for the install path to report:
    /// <c>AnyPresent</c> false means agy is simply not on ADC (nothing to say); <c>Missing</c>
    /// non-empty with <c>AnyPresent</c> true is a partial trio — never a working agy configuration,
    /// so always worth a warning.</summary>
    public static (bool AnyPresent, IReadOnlyList<string> Missing) Status(
            IReadOnlyDictionary<string, string> env, bool signInReachable = false) {
        var missing = new List<string>();
        if (!env.ContainsKey(ProjectKey))                                        missing.Add(ProjectKey);
        if (!env.TryGetValue(FlagKey, out var flag) || flag != FlagEnabled)        missing.Add($"{FlagKey}={FlagEnabled}");
        if (!env.ContainsKey(CredentialsKey))                                    missing.Add(CredentialsKey);

        // Where agy can reach its own sign-in only the flag puts it on ADC, and the other two may be
        // Gemini's. Elsewhere any member counts, so an exported AGY_ADC_AUTH=0 still draws the warning.
        var anyPresent = signInReachable
            ? flag == FlagEnabled
            : env.ContainsKey(ProjectKey) || env.ContainsKey(FlagKey) || env.ContainsKey(CredentialsKey);

        return (anyPresent, missing);
    }
}
