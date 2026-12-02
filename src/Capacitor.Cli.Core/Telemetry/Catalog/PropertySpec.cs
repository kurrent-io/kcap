namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>A property the payload may carry: an enum from <paramref name="Values"/>, a bool, an int within
/// <paramref name="Min"/>..<paramref name="Max"/>, or an id matching <paramref name="Pattern"/> in full.</summary>
public sealed record PropertySpec(
    string Name, PropertyKind Kind, IReadOnlyList<string>? Values = null, int Min = 0, int Max = 0,
    string? Pattern = null, string Description = "");
