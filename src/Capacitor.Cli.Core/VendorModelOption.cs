using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core;

/// One launchable model a daemon advertises for a vendor. Value is what the launch wire carries
/// (for Pi, `provider/id`); Label is what a picker shows. Efforts are the effort levels the model
/// takes: empty for none, null when the vendor does not say.
public sealed record VendorModelOption(
        string Value, string Label,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Efforts = null) {
    // Catalogs are compared to decide whether to republish, so the levels compare by content.
    public bool Equals(VendorModelOption? other) =>
        other is not null && Value == other.Value && Label == other.Label
     && (Efforts is null ? other.Efforts is null : other.Efforts is not null && Efforts.AsSpan().SequenceEqual(other.Efforts));

    public override int GetHashCode() => HashCode.Combine(Value, Label, Efforts?.Length);
}
