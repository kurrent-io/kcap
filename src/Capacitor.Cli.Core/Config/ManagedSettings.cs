using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Config;

/// <summary>
/// The settings device management owns, in <c>config.json</c>'s own shape. A managed value wins over
/// everything the user controls; a key it leaves out keeps today's precedence. Objects merge key by
/// key, anything else — a list included — replaces the user's value whole, and a JSON <c>null</c>
/// manages nothing.
/// </summary>
public sealed class ManagedSettings {
    readonly JsonObject _doc;

    ManagedSettings(JsonObject doc, IReadOnlyList<string> origins) {
        _doc    = doc;
        Origins = origins;
    }

    public static readonly ManagedSettings None = new(new JsonObject(), []);

    /// <summary>The files the values came from, for messages.</summary>
    public IReadOnlyList<string> Origins { get; }

    public bool IsEmpty => LeafPaths(_doc, "").Count == 0;

    public static bool TryParse(string json, string origin, out ManagedSettings settings) {
        settings = None;

        JsonNode? node;
        try {
            node = JsonNode.Parse(json);
        } catch (JsonException) {
            return false;
        }

        if (node is not JsonObject doc) return false;

        Normalize(doc);

        var candidate = new ManagedSettings(doc, [origin]);
        // A value of the wrong type would fail every config read, so the whole source is refused.
        try {
            candidate.Apply(ProfileConfig.Fresh());
        } catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException) {
            return false;
        }

        settings = candidate;
        return true;
    }

    // Writers store a server address canonicalised, so a managed one written back may differ from the managed text.
    static bool IsManagedValue(string[] path, JsonNode? written, JsonNode? managed) =>
        JsonNode.DeepEquals(written, managed)
     || path is [.., "server_url"]
     && written is JsonValue w && w.TryGetValue<string>(out var a)
     && managed is JsonValue m && m.TryGetValue<string>(out var b)
     && Auth.ServerIdentity.SameServer(a, b);

    // A value a profile cannot use manages nothing rather than locking the key: an unknown visibility would become
    // org_public, the widest default, and a host that is not a usable URL would be ignored yet still refuse edits.
    // A known visibility is lower-cased as a user's own is on read, so the stored document stays what Apply writes,
    // for Protect to recognise.
    // A key config.json does not have, such as a configuration profile's own Payload keys, manages nothing either.
    static void Normalize(JsonObject doc) {
        DropUnknown(doc, ConfigKeys);
        if (doc["profiles"] is not JsonObject profiles) return;

        foreach (var (name, node) in profiles.ToList()) {
            if (node is not JsonObject profile) continue;

            var dropped = DropUnknown(profile, ProfileKeyNames);
            if (profile["default_visibility"] is JsonValue v && v.TryGetValue<string>(out var raw)) {
                var normalized = raw.ToLowerInvariant();
                if (AppConfig.ValidVisibilities.Contains(normalized)) profile["default_visibility"] = normalized;
                else dropped = profile.Remove("default_visibility");
            }

            if (profile["hosts"] is JsonObject hosts) {
                var droppedHost = DropUnknown(hosts, HostKeyNames);
                foreach (var (key, host) in hosts.ToList()) {
                    if (host is JsonValue h && h.TryGetValue<string>(out var url) && !HostsSettings.IsValid(url))
                        droppedHost = hosts.Remove(key) | droppedHost;
                }

                if (droppedHost && hosts.Count == 0) profile.Remove("hosts");
                dropped |= droppedHost;
            }

            // Nor does it declare a profile it alone put there.
            if (dropped && profile.Count == 0) profiles.Remove(name);
        }
    }

    static readonly HashSet<string> ConfigKeys      = [.. ProfileConfigJsonContext.Default.ProfileConfig.Properties.Select(p => p.Name)];
    static readonly HashSet<string> ProfileKeyNames = [.. ProfileConfigJsonContext.Default.Profile.Properties.Select(p => p.Name)];
    static readonly HashSet<string> HostKeyNames    = [.. ProfileConfigJsonContext.Default.HostsSettings.Properties.Select(p => p.Name)];

    static bool DropUnknown(JsonObject obj, HashSet<string> known) {
        var dropped = false;
        foreach (var key in obj.Select(p => p.Key).Where(k => !known.Contains(k)).ToList()) dropped = obj.Remove(key) | dropped;

        return dropped;
    }

    /// <summary>These settings with <paramref name="later"/>'s values laid over them.</summary>
    public ManagedSettings Then(ManagedSettings later) {
        if (later.Origins.Count == 0) return this;
        if (Origins.Count == 0) return later;

        var merged = (JsonObject)_doc.DeepClone();
        Overlay(merged, later._doc);

        return new(merged, [.. Origins, .. later.Origins]);
    }

    /// <summary>The managed <c>active_profile</c>, which outranks every way of selecting a profile.</summary>
    public string? ActiveProfile =>
        _doc["active_profile"] is JsonValue v && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;

    /// <summary>Whether the value at a <c>config.json</c> path is managed, or anything beneath it is.</summary>
    public bool Manages(params string[] path) {
        JsonNode? node = _doc;

        foreach (var segment in path) {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(segment, out node) || node is null) return false;
        }

        return node is not JsonObject inner || LeafPaths(inner, "").Count > 0;
    }

    /// <summary>Whether these settings declare profile <paramref name="name"/>, even with no values in it: the
    /// overlay lists such a profile whatever config.json says.</summary>
    public bool DeclaresProfile(string name) => _doc["profiles"] is JsonObject profiles && profiles[name] is JsonObject;

    /// <summary>Whether a key of profile <paramref name="profile"/>, as <c>kcap config</c> spells it
    /// (<c>server_url</c>, <c>hosts.npm_registry</c>), is managed.</summary>
    public bool ManagesProfileKey(string profile, string dottedKey) =>
        Manages(["profiles", profile, .. dottedKey.Split('.')]);

    /// <summary>The managed keys of <paramref name="profile"/>, dotted, in file order.</summary>
    public IReadOnlyList<string> ProfileKeys(string profile) =>
        _doc["profiles"] is JsonObject profiles && profiles[profile] is JsonObject p ? LeafPaths(p, "") : [];

    /// <summary>Every managed key, dotted from the root (<c>profiles.default.server_url</c>).</summary>
    public IReadOnlyList<string> AllKeys => LeafPaths(_doc, "");

    /// <summary>What the user configured, with the managed values laid over it.</summary>
    public ProfileConfig Apply(ProfileConfig config) {
        if (Origins.Count == 0) return config;

        var node = JsonSerializer.SerializeToNode(config, ProfileConfigJsonContext.Default.ProfileConfig)!.AsObject();
        Overlay(node, _doc);

        var applied = node.Deserialize(ProfileConfigJsonContext.Default.ProfileConfig)!;
        foreach (var (name, profile) in applied.Profiles.ToList()) {
            if (ProfileKeys(name) is { Count: > 0 } keys)
                applied.Profiles[name] = profile with { ManagedKeys = ManagedProfileKeys.Of(keys) };
        }

        return applied with { Managed = this };
    }

    /// <summary>
    /// <paramref name="next"/> with every managed path that now holds the managed value put back to what
    /// <paramref name="before"/> held, so a write that round-trips the effective config never stores a
    /// managed value as if the user had chosen it.
    /// </summary>
    public ProfileConfig Protect(ProfileConfig before, ProfileConfig next) {
        if (Origins.Count == 0) return next;

        var was  = JsonSerializer.SerializeToNode(before, ProfileConfigJsonContext.Default.ProfileConfig)!.AsObject();
        var will = JsonSerializer.SerializeToNode(next, ProfileConfigJsonContext.Default.ProfileConfig)!.AsObject();
        var changed = false;

        foreach (var path in LeafSegments(_doc, [])) {
            var original = At(was, path);
            var written  = At(will, path);

            // Only the managed value itself leaking back is put right; anything else was the caller's choice.
            if (JsonNode.DeepEquals(original, written) || !IsManagedValue(path, written, At(_doc, path))) continue;

            SetAt(will, path, (original ?? DefaultAt(path))?.DeepClone());
            changed = true;

            // A profile the user never had is not created just to hold a managed value.
            if (path is ["profiles", var name, ..] && was["profiles"]?[name] is null && IsFresh(will["profiles"]?[name]))
                ((JsonObject)will["profiles"]!).Remove(name);
        }

        return changed ? will.Deserialize(ProfileConfigJsonContext.Default.ProfileConfig)! : next;
    }

    static JsonObject FreshProfile() =>
        JsonSerializer.SerializeToNode(new Profile(), ProfileConfigJsonContext.Default.Profile)!.AsObject();

    static JsonNode? DefaultAt(string[] path) => path is ["profiles", _, .. var rest]
        ? At(FreshProfile(), rest)
        : At(JsonSerializer.SerializeToNode(ProfileConfig.Fresh(), ProfileConfigJsonContext.Default.ProfileConfig)!.AsObject(), path);

    static bool IsFresh(JsonNode? profile) =>
        profile is JsonObject obj
     && JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(obj.Deserialize(ProfileConfigJsonContext.Default.Profile), ProfileConfigJsonContext.Default.Profile),
            FreshProfile());

    static JsonNode? At(JsonObject root, string[] path) {
        JsonNode? node = root;
        foreach (var segment in path) {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(segment, out node)) return null;
        }

        return node;
    }

    static void SetAt(JsonObject root, string[] path, JsonNode? value) {
        var obj = root;
        foreach (var segment in path[..^1]) {
            if (obj[segment] is not JsonObject child) {
                child = new JsonObject();
                obj[segment] = child;
            }

            obj = child;
        }

        obj[path[^1]] = value;
    }

    static void Overlay(JsonObject target, JsonObject managed) {
        foreach (var (key, value) in managed) {
            if (value is null) continue;

            if (value is JsonObject inner) {
                if (target[key] is not JsonObject existing) {
                    existing    = new JsonObject();
                    target[key] = existing;
                }

                Overlay(existing, inner);
            } else {
                target[key] = value.DeepClone();
            }
        }
    }

    static List<string> LeafPaths(JsonObject obj, string prefix) =>
        LeafSegments(obj, []).Select(p => string.Join('.', p)).Select(p => prefix.Length == 0 ? p : prefix + "." + p).ToList();

    static IEnumerable<string[]> LeafSegments(JsonObject obj, string[] prefix) {
        foreach (var (key, value) in obj) {
            if (value is null) continue;

            string[] path = [.. prefix, key];
            if (value is JsonObject inner) {
                foreach (var leaf in LeafSegments(inner, path)) yield return leaf;
            } else {
                yield return path;
            }
        }
    }
}
