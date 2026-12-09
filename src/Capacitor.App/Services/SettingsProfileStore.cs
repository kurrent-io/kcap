using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Services;

/// Edits only the profile the daemon graph is attached to, preserving concurrent config changes.
public sealed class SettingsProfileStore(ConfigRoot config, string profileName, string serverUrl) {
    public string ProfileName => profileName;
    public string ServerUrl => serverUrl;

    public DaemonSettings Load() {
        return LoadProfile().Daemon ?? new DaemonSettings();
    }

    public Profile LoadProfile() {
        if (!ConfigMutator.TryLoadEffective(config, out var current))
            throw new InvalidOperationException("Could not read the profile settings.");
        return Profile(current);
    }

    /// <param name="keepVisibility">Leaves the audience on disk as it is now, whatever this page last read.</param>
    /// <param name="locked">Keys the page showed as managed: their displayed values are the organization's, never the user's.</param>
    /// <remarks>A managed field keeps the user's own value on disk, so removing management restores it.</remarks>
    public Task SaveCaptureAsync(Profile values, CancellationToken ct, bool keepVisibility = false, IReadOnlySet<string>? locked = null) =>
        ConfigMutator.MutateStrictAsync(config, current => {
            var profile = Writable(current);
            var managed = config.Managed.Load();
            bool Keep(string key) => locked?.Contains(key) == true || managed.ManagesProfileKey(profileName, key);
            return current with {
                Profiles = new Dictionary<string, Profile>(current.Profiles) {
                    [profileName] = profile with {
                        DefaultVisibility = keepVisibility || Keep("default_visibility") ? profile.DefaultVisibility : values.DefaultVisibility,
                        AllowedRepos = Keep("allowed_repos") ? profile.AllowedRepos : values.AllowedRepos,
                        ExcludedRepos = Keep("excluded_repos") ? profile.ExcludedRepos : values.ExcludedRepos,
                        AllowedPaths = Keep("allowed_paths") ? profile.AllowedPaths : values.AllowedPaths,
                        ExcludedPaths = Keep("excluded_paths") ? profile.ExcludedPaths : values.ExcludedPaths,
                    }
                }
            };
        }, ct);

    public Task SaveGrokBotRecordAsync(bool record, CancellationToken ct) =>
        ConfigMutator.MutateStrictAsync(config, current => {
            var profile = Writable(current);
            return current with {
                Profiles = new Dictionary<string, Profile>(current.Profiles) {
                    [profileName] = profile with { GrokBot = (profile.GrokBot ?? new GrokBotSettings()) with { Record = record } }
                }
            };
        }, ct);

    /// <summary>Whether device management sets <paramref name="dottedKey"/> on this profile, so saving it changes nothing.</summary>
    public bool Manages(string dottedKey) =>
        ConfigMutator.TryLoadEffective(config, out var current) && current.Managed.ManagesProfileKey(profileName, dottedKey);

    public Task SaveCapacityAsync(int capacity, CancellationToken ct) =>
        SaveAsync(settings => settings with { MaxAgents = capacity }, ct);

    public Task SaveAutoResumeAsync(bool autoResume, CancellationToken ct) =>
        SaveAsync(settings => settings with { AutoResume = autoResume }, ct);

    public async Task<string?> SaveNameAsync(string name, CancellationToken ct) {
        string? previous = null;
        await SaveAsync(settings => {
            previous = settings.Name;
            return settings with { Name = name };
        }, ct);
        return previous;
    }

    public Task RestoreNameAsync(string expected, string? previous, CancellationToken ct) =>
        SaveAsync(settings => settings.Name == expected ? settings with { Name = previous } : settings, ct);

    Task SaveAsync(Func<DaemonSettings, DaemonSettings> update, CancellationToken ct) =>
        ConfigMutator.MutateStrictAsync(config, current => {
            var profile = Writable(current);
            return current with {
                Profiles = new Dictionary<string, Profile>(current.Profiles) {
                    [profileName] = profile with { Daemon = update(profile.Daemon ?? new DaemonSettings()) }
                }
            };
        }, ct);

    internal const string ProfileChangedMessage = "The configured profile changed. Restart the app before editing settings.";

    internal static string SaveFailureText(Exception error, string fallback) => error switch {
        ConfigUnreadableException unreadable =>
            $"kcap couldn’t read its settings at {unreadable.ConfigPath}. Check that you can open the file or restore a working copy, then try again.",
        InvalidOperationException { Message: ProfileChangedMessage } => ProfileChangedMessage,
        _ => fallback,
    };

    /// <summary>The user's own entry for the profile, after checking the bound server against the effective one: a
    /// managed server_url differs from what the user wrote, and a managed-only profile has no entry yet.</summary>
    Profile Writable(ProfileConfig current) {
        Profile(config.Managed.Load().Apply(current));
        return current.Profiles.TryGetValue(profileName, out var own) ? own : new Profile();
    }

    Profile Profile(ProfileConfig current) {
        if (!current.Profiles.TryGetValue(profileName, out var profile) ||
            !ServerIdentity.Matches(profile.ServerUrl, serverUrl))
            throw new InvalidOperationException(ProfileChangedMessage);
        return profile;
    }
}
