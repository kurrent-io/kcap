namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Builders for the property shapes events share.</summary>
static class CatalogProperties {
    /// <summary>An enum declared from <typeparamref name="T"/>'s wire values, with <c>other</c> for anything outside them.</summary>
    public static PropertySpec Enum<T>(string name, string description, Func<T, string> wire) where T : struct, System.Enum =>
        new(name, PropertyKind.Enum, [.. System.Enum.GetValues<T>().Select(wire).Append("other").Distinct()], Description: description);

    public static PropertySpec Bool(string name, string description) => new(name, PropertyKind.Bool, Description: description);

    public static PropertySpec Result(string description) =>
        new("result", PropertyKind.Enum, ["success", "error", "cancelled"], Description: description);

    public static PropertySpec Duration(string description, string name = "duration_bucket") =>
        new(name, PropertyKind.Enum, [.. System.Enum.GetValues<DurationBucket>().Select(b => b.Wire())], Description: description);
}
