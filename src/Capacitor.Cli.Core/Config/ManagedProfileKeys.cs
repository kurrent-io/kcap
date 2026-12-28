using System.Collections.Frozen;

namespace Capacitor.Cli.Core.Config;

/// <summary>The keys device management sets on one profile, dotted as <c>kcap config</c> spells them
/// (<c>daemon.max_agents</c>). Carried on the <see cref="Profile"/> so code holding only a profile can let a
/// managed value beat an environment variable or a flag. Equal by content, so a profile stays a value.</summary>
public sealed class ManagedProfileKeys : IEquatable<ManagedProfileKeys> {
    readonly FrozenSet<string> _keys;

    ManagedProfileKeys(FrozenSet<string> keys) => _keys = keys;

    public static readonly ManagedProfileKeys None = new(FrozenSet<string>.Empty);

    public static ManagedProfileKeys Of(IEnumerable<string> keys) {
        var set = keys.ToFrozenSet(StringComparer.Ordinal);

        return set.Count == 0 ? None : new(set);
    }

    public bool Contains(string dottedKey) => _keys.Contains(dottedKey);

    public bool Equals(ManagedProfileKeys? other) => other is not null && _keys.SetEquals(other._keys);

    public override bool Equals(object? obj) => Equals(obj as ManagedProfileKeys);

    public override int GetHashCode() => _keys.Count;
}
