using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Builds the PostHog <c>/batch/</c> request body.</summary>
public static class PostHogPayload {
    const string SaasSuffix = ".kcap.ai";

    /// <summary>
    /// The `organization` group value, or null when it cannot be derived soundly.
    ///
    /// The server sets the group from `Tenant:Name`, which the Helm chart populates from the
    /// tenant slug — and a SaaS tenant is served at {slug}.kcap.ai, so the host label IS the
    /// group. That correspondence exists ONLY for SaaS: on a self-hosted deployment
    /// `Tenant:Name` defaults to "local" and is otherwise operator-chosen with no relationship
    /// to the hostname, so deriving a group there would produce one that looks joined to the
    /// server's but is not.
    /// </summary>
    public static string? OrgGroup(string? serverUrl) {
        if (string.IsNullOrWhiteSpace(serverUrl)) return null;
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)) return null;

        var host = uri.Host.ToLowerInvariant();
        if (!host.EndsWith(SaasSuffix, StringComparison.Ordinal)) return null;

        var slug = host[..^SaasSuffix.Length];

        return slug.Length == 0 || slug.Contains('.') ? null : slug;
    }

    /// <summary>
    /// The batch body, holding only what <paramref name="catalog"/> declares: an undeclared event or property is
    /// dropped, an enum value outside its list becomes <c>other</c>, and an int out of range, an id of the wrong
    /// shape or a non-scalar value is dropped. Null when no event survives.
    /// </summary>
    public static string? Build(
            IReadOnlyList<TelemetryEvent> events, string token, string distinctId, TelemetryCatalog catalog) {
        var batch = new JsonArray();

        foreach (var e in events) {
            if (!catalog.TryGet(e.Name, out var spec)) continue;

            var props = new JsonObject();
            foreach (var (name, value) in e.Properties) {
                if (catalog.Property(spec, name) is { } declared && Allowed(declared, value) is { } kept)
                    props[name] = kept;
            }

            // Derived from the checked org, so the group never carries a value the property could not.
            if (props["org"] is { } org) props["$groups"] = new JsonObject { ["organization"] = org.DeepClone() };

            props["distinct_id"]             = distinctId;
            props["$process_person_profile"] = false;
            // $ip: null alone does not stop GeoIP enrichment, which falls back to the connecting IP; $geoip_disable does.
            props["$ip"]                     = null;
            props["$geoip_disable"]          = true;

            // A JsonNode?-typed local: Add(new JsonObject …) binds the generic Add<T>, which is not AOT-safe.
            JsonNode? entry = new JsonObject {
                ["event"]      = e.Name,
                ["properties"] = props,
                ["timestamp"]  = e.Timestamp.ToString("o"),
            };
            batch.Add(entry);
        }

        if (batch.Count == 0) return null;

        return new JsonObject {
            ["api_key"] = token,
            ["batch"]   = batch,
        }.ToJsonString();
    }

    static JsonNode? Allowed(PropertySpec spec, JsonNode? value) {
        if (value is not JsonValue scalar) return null;

        var kind = scalar.GetValueKind();

        switch (spec.Kind) {
            case PropertyKind.Bool when kind is JsonValueKind.True or JsonValueKind.False:
                return JsonValue.Create(kind == JsonValueKind.True);

            case PropertyKind.Int when kind == JsonValueKind.Number
                                    && long.TryParse(scalar.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                                    && n >= spec.Min && n <= spec.Max:
                return JsonValue.Create(n);

            case PropertyKind.Id when kind == JsonValueKind.String && spec.Pattern is { } pattern
                                   && scalar.GetValue<string>() is var id && Regex.Match(id, pattern) is { Success: true } m
                                   && m.Index == 0 && m.Length == id.Length:
                return JsonValue.Create(id);

            case PropertyKind.Enum when spec.Values is { } values:
                var text = kind == JsonValueKind.String ? scalar.GetValue<string>() : null;
                if (text is not null && values.Contains(text)) return JsonValue.Create(text);
                return values.Contains("other") ? JsonValue.Create("other") : null;

            default:
                return null;
        }
    }
}
