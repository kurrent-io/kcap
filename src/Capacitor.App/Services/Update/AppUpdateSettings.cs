using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Services.Update;

/// The update check and the update feed, kept in the active profile of config.json beside the
/// command line's own <c>update_check</c>, and locked when device management sets them.
public sealed class AppUpdateSettings(ConfigRoot config, Func<string, string?> getEnv) {
    public const string FeedKey  = "hosts.desktop_app_feed";
    public const string CheckKey = "update_check";

    public AppUpdateSettingsState Read() {
        ProfileConfig effective;
        try {
            effective = AppConfig.LoadEffective(config);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            return new(true, false, null, false, UpdateFeed.Resolve(getEnv), [], [], ProfileConfig.DefaultName);
        }

        var name    = effective.ActiveName;
        var managed = effective.Managed;

        return new(
            effective.Active?.UpdateCheck ?? true,
            managed.ManagesProfileKey(name, CheckKey),
            HostsSettings.ConfiguredDesktopAppFeed(effective.Active?.Hosts),
            managed.ManagesProfileKey(name, FeedKey),
            UpdateFeed.Resolve(getEnv, effective),
            managed.AllKeys,
            managed.Origins,
            name);
    }

    /// Null on success, otherwise why nothing was saved.
    public Task<string?> SetCheckAsync(bool enabled) =>
        WriteAsync(CheckKey, p => p with { UpdateCheck = enabled });

    /// An empty <paramref name="feed"/> clears the user's feed. Null on success, otherwise why nothing was saved.
    public Task<string?> SetFeedAsync(string? feed) {
        var trimmed = string.IsNullOrWhiteSpace(feed) ? null : feed.Trim();
        if (trimmed is not null && !HostsSettings.IsValid(trimmed))
            return Task.FromResult<string?>("Enter an absolute http or https address with no query or fragment.");

        return WriteAsync(FeedKey, p => p with { Hosts = (p.Hosts ?? new HostsSettings()) with { DesktopAppFeed = trimmed } });
    }

    async Task<string?> WriteAsync(string key, Func<Profile, Profile> change) {
        var state = Read();
        if (state.ManagedKeys.Contains($"profiles.{state.ProfileName}.{key}"))
            return "Your organization manages this setting.";

        try {
            await ConfigMutator.MutateAsync(config, c => c with {
                Profiles = new Dictionary<string, Profile>(c.Profiles) {
                    [state.ProfileName] = change(c.Profiles.GetValueOrDefault(state.ProfileName) ?? new Profile())
                }
            }).ConfigureAwait(false);

            return null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException) {
            return "Could not save this choice.";
        }
    }
}
