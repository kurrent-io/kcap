namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record EventSpec(
    string Name, string Question, string Sources, string Fires, string MustNotFire,
    IReadOnlyList<PropertySpec> Properties, string Volume, string ReadBy);
