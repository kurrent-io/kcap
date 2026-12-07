using System.Collections.Frozen;

namespace Capacitor.Cli.Core.Config;

/// <param name="Readable">False when the file exists but is empty or cannot be parsed; every feature then reads off.</param>
public sealed record ExperimentalSettingsRead(bool Readable, IReadOnlyDictionary<string, bool> Features, string? Problem) {
    public static ExperimentalSettingsRead Empty { get; } = new(true, FrozenDictionary<string, bool>.Empty, null);

    /// <summary>True once desktop-only features are saved for the whole app. Before then, each profile
    /// still reads its own saved value for them.</summary>
    public bool AppWide { get; init; }

    public bool IsEnabled(string id) => Features.TryGetValue(id, out var on) && on;

    public bool IsSet(string id) => Features.ContainsKey(id);

    /// <summary>The saved value, or the feature's own default when the profile never set it.</summary>
    public bool IsOn(ExperimentalFeature feature) => Features.TryGetValue(feature.Id, out var on) ? on : feature.OnByDefault;
}
