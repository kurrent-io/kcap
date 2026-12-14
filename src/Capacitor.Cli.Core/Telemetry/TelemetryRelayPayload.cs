using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Builds chunked <c>POST /api/analytics/events</c> bodies matching the server relay contract.</summary>
public static partial class TelemetryRelayPayload {
    public const int MaxEventsPerBatch = 100;
    public const int MaxBatchBytes     = 60 * 1024;

    public static readonly TimeSpan OldestAge     = TimeSpan.FromDays(7);
    public static readonly TimeSpan FurthestAhead = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Validates events against <paramref name="catalog"/> and the server's timestamp window, stamps
    /// <c>install_id</c> from <paramref name="deviceId"/> when well-formed, derives deterministic
    /// <c>client_event_id</c>s, and splits into batches within the server's count and byte caps.
    /// Returns an empty list when no event survives validation.
    /// </summary>
    public static IReadOnlyList<(string Body, IReadOnlyList<TelemetryEvent> Events)> BuildBatches(
            IReadOnlyList<TelemetryEvent> events, string deviceId, TelemetryCatalog catalog, DateTimeOffset now) {
        var entries        = new List<(JsonObject Json, TelemetryEvent Source)>(events.Count);
        var validInstallId = IsInstallId(deviceId);
        var minTimestamp   = now - OldestAge;
        var maxTimestamp   = now + FurthestAhead;

        for (var i = 0; i < events.Count; i++) {
            var e = events[i];
            if (e.Timestamp < minTimestamp || e.Timestamp > maxTimestamp) continue;
            if (!catalog.TryGet(e.Name, out var spec)) continue;

            var props = new JsonObject();
            foreach (var (name, value) in e.Properties) {
                if (catalog.Property(spec, name) is { } declared && PostHogPayload.Allowed(declared, value) is { } kept)
                    props[name] = kept;
            }

            if (validInstallId && props["install_id"] is null) props["install_id"] = deviceId;

            var entry = new JsonObject {
                ["event"]           = e.Name,
                ["timestamp"]       = e.Timestamp.ToString("o"),
                ["properties"]      = props,
                ["client_event_id"] = ClientEventId(deviceId, e, props),
            };
            if (Encoding.UTF8.GetByteCount(entry.ToJsonString()) + 15 > MaxBatchBytes) continue;

            entries.Add((entry, e));
        }

        if (entries.Count == 0) return [];

        var batches       = new List<(string Body, IReadOnlyList<TelemetryEvent> Events)>();
        var current       = new JsonArray();
        var currentEvents = new List<TelemetryEvent>();
        var currentBytes  = 14; // {"events":[]}

        foreach (var (entry, source) in entries) {
            var entryBytes = Encoding.UTF8.GetByteCount(entry.ToJsonString()) + 1;
            if (current.Count > 0 && (current.Count >= MaxEventsPerBatch || currentBytes + entryBytes > MaxBatchBytes)) {
                batches.Add((SerializeBatch(current), currentEvents));
                current       = new JsonArray();
                currentEvents = [];
                currentBytes  = 14;
            }

            // JsonNode?-typed local avoids generic JsonArray.Add<T>, which is not NativeAOT-safe.
            JsonNode? node = entry;
            current.Add(node);
            currentEvents.Add(source);
            currentBytes += entryBytes;
        }

        if (current.Count > 0) batches.Add((SerializeBatch(current), currentEvents));

        return batches;
    }

    public static bool IsInstallId(string? id) => !string.IsNullOrEmpty(id) && InstallIdRegex().IsMatch(id);

    static string SerializeBatch(JsonArray events) =>
        new JsonObject { ["events"] = events }.ToJsonString();

    static string ClientEventId(string deviceId, TelemetryEvent e, JsonObject props) {
        // TelemetrySpool strips join_id before writing to disk, so hashing it would change client_event_id on replay.
        var hashedProps = props;
        if (props.ContainsKey(SetupJoin.PropertyName)) {
            hashedProps = (JsonObject)props.DeepClone();
            hashedProps.Remove(SetupJoin.PropertyName);
        }
        var input = $"{deviceId}\0{e.Name}\0{e.Timestamp:o}\0{hashedProps.ToJsonString()}";
        var hash  = SHA256.HashData(Encoding.UTF8.GetBytes(input));

        return new Guid(hash.AsSpan(0, 16)).ToString("D");
    }

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex InstallIdRegex();
}
