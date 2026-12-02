using System.Globalization;
using System.Text;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Renders the catalog as <c>docs/telemetry/events.md</c>, in catalog order with LF line endings.</summary>
public static class CatalogMarkdown {
    const string Header =
        "This file is generated from the telemetry catalog in code (`TelemetryCatalog`); do not edit it by hand. " +
        "Regenerate it by running `EventsFileTests` with `KCAP_UPDATE_EVENTS_FILE=1`. " +
        "Usage data never carries names, emails, usernames, paths, repository or branch names, hostnames, URLs, free text, " +
        "error messages, or ids of things users create. Allowed values are closed enums, bools, bounded integers, duration " +
        "buckets and fixed-shape ids. Anything a spec does not declare is dropped before sending, and an enum value outside " +
        "its list is sent as `other`.";

    public static string Render(IReadOnlyList<PropertySpec> shared, IReadOnlyList<EventSpec> events) {
        var sb = new StringBuilder();
        sb.Append("# Usage-data events\n\n").Append(Header).Append("\n\n");
        sb.Append("## Shared properties\n\nEvery event may carry these.\n\n");
        Table(sb, shared);

        foreach (var spec in events) {
            sb.Append("\n## `").Append(spec.Name).Append("`\n\n");
            sb.Append("- **Question:** ").Append(Cell(spec.Question)).Append('\n');
            sb.Append("- **Sources:** ").Append(Cell(spec.Sources)).Append('\n');
            sb.Append("- **Fires:** ").Append(Cell(spec.Fires)).Append('\n');
            sb.Append("- **Must not fire:** ").Append(Cell(spec.MustNotFire)).Append('\n');
            sb.Append("- **Volume:** ").Append(Cell(spec.Volume)).Append('\n');
            sb.Append("- **Read by:** ").Append(Cell(spec.ReadBy)).Append("\n\n");

            if (spec.Properties.Count == 0) sb.Append("No properties beyond the shared ones.\n");
            else Table(sb, spec.Properties);
        }

        return sb.ToString();
    }

    static void Table(StringBuilder sb, IReadOnlyList<PropertySpec> properties) {
        sb.Append("| Property | Type | Allowed values | Description |\n| --- | --- | --- | --- |\n");

        foreach (var p in properties) {
            sb.Append("| `").Append(p.Name).Append("` | ").Append(p.Kind.ToString().ToLowerInvariant())
                .Append(" | ").Append(Allowed(p)).Append(" | ").Append(Cell(p.Description)).Append(" |\n");
        }
    }

    static string Allowed(PropertySpec p) => p.Kind switch {
        PropertyKind.Enum => string.Join(", ", (p.Values ?? []).Select(v => $"`{v}`")),
        PropertyKind.Bool => "`true`, `false`",
        PropertyKind.Int  => string.Create(CultureInfo.InvariantCulture, $"{p.Min} to {p.Max}"),
        _                 => $"matches `{Cell(p.Pattern ?? "")}`",
    };

    static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
}
