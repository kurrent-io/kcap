namespace Capacitor.App.Services.Update;

/// <param name="ManagedKeys">Every managed key, dotted from the root of config.json.</param>
public sealed record AppUpdateSettingsState(
    bool CheckEnabled, bool CheckManaged, string? Feed, bool FeedManaged, string EffectiveFeed,
    IReadOnlyList<string> ManagedKeys, IReadOnlyList<string> Origins, string ProfileName);
