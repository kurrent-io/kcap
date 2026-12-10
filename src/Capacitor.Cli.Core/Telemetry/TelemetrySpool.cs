using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Skills;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// Failure fallback for the in-memory queue: events that could not be delivered land here and
/// are replayed by the next successful flush from any kcap process. Bounded and drop-oldest, so
/// a permanently offline machine can never grow the file without limit.
/// <para>Each line carries the saved opt-out count of the sink that spilled it, and only a sink built under the same
/// count replays it: a line from before an opt-out, which a spill or a failed clear can leave behind, is never sent
/// after a later opt-in. A successful flush still clears the whole file, so a sink outlived by a switch drops the
/// lines spilled under the newer count; that loses data, never consent.</para>
/// </summary>
public sealed class TelemetrySpool(string path, int maxEvents = 2000) {
    const string DefaultName = "telemetry-events.jsonl";

    const string LegacyPattern = "telemetry-spool*";

    /// <summary>
    /// The spool every kcap process sharing this config directory and sending to
    /// <paramref name="endpoint"/> reads and writes. One per endpoint, so an event captured under one
    /// profile's host is never replayed to another's.
    /// </summary>
    public static TelemetrySpool For(ConfigRoot config, string endpoint = HostsSettings.DefaultTelemetry) =>
        EndpointHash(endpoint) is { } hash ? new(config.Path($"telemetry-events-{hash}.jsonl")) : new(config.Path(DefaultName));

    /// <summary>Names <paramref name="endpoint"/> on disk: null for the default host, a hash of any other.</summary>
    public static string? EndpointHash(string endpoint) {
        var key = endpoint.Trim().TrimEnd('/').ToLowerInvariant();

        return key == HostsSettings.DefaultTelemetry ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
    }

    /// <summary>Deletes every endpoint's spool and unreachable marker, including the <c>telemetry-spool*</c> files
    /// older builds still write, which this build never reads, and the MCP tool use not yet sent.</summary>
    public static void ClearAll(ConfigRoot config) {
        try { Directory.Delete(config.Path(McpUsageLedger.DirectoryName), recursive: true); } catch { /* ignored */ }

        try {
            var dir = Path.GetDirectoryName(config.Path(DefaultName))!;
            if (!Directory.Exists(dir)) return;

            foreach (var pattern in (string[])[LegacyPattern, "telemetry-events*"])
            foreach (var file in Directory.EnumerateFiles(dir, pattern))
                try { File.Delete(file); } catch { /* ignored */ }
        } catch { /* ignored */ }
    }

    /// <summary>Deletes the <c>telemetry-spool*</c> files older builds wrote beside this spool, which this build never
    /// reads.</summary>
    public void ClearLegacy() {
        try {
            var dir = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(dir)) return;

            foreach (var file in Directory.EnumerateFiles(dir, LegacyPattern))
                try { File.Delete(file); } catch { /* ignored */ }
        } catch { /* ignored */ }
    }

    /// <param name="optOuts">The saved opt-out count the spilling sink was built under, stamped on every line.</param>
    public void Append(IReadOnlyList<TelemetryEvent> events, int optOuts) {
        if (events.Count == 0) return;

        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lines = events.Select(e => Serialize(e, optOuts)).ToList();
            File.AppendAllLines(path, lines);
            Trim();
        } catch {
            // Telemetry code must NEVER throw. Path validation and other rare exceptions
            // have escaped enumerated filters twice already in this namespace. The never-throw
            // constraint is absolute — losing spooled telemetry is never worth failing a command.
        }
    }

    /// <summary>What a sink built under <paramref name="optOuts"/> may replay; a line with no count, or another count,
    /// is left out, and goes with the spool when it is cleared.</summary>
    public IReadOnlyList<TelemetryEvent> DrainAll(int optOuts) {
        try {
            if (!File.Exists(path)) return [];

            return File.ReadAllLines(path)
                       .Select(line => Deserialize(line, optOuts))
                       .OfType<TelemetryEvent>()
                       .ToList();
        } catch {
            // Telemetry code must NEVER throw. Path-validation exceptions like PathTooLongException,
            // NotSupportedException, or ArgumentException are theoretically reachable from a
            // pathological KCAP_CONFIG_DIR. This catch is defence-in-depth; triggering a read or
            // delete failure deterministically across platforms requires filesystem states a unit
            // test can't reliably create (permission-denied files, exclusive locks), so this is
            // not unit-tested. The constraint is absolute: graceful degradation is required.
            return [];
        }
    }

    /// <summary>
    /// Best effort. If Clear fails, the spool replays duplicates on the next drain, which
    /// over-counts slightly — strictly better than failing the user's command. Note: DrainAll
    /// followed by Clear is not atomic. If another kcap process appends between drain and clear,
    /// those events are deleted, not duplicated — an accepted cost of distributed best-effort
    /// telemetry. Concurrent appends during DrainAll can also hit file-sharing IOException,
    /// causing the entire batch to no-op.
    /// </summary>
    public void Clear() {
        try {
            if (File.Exists(path)) File.Delete(path);
        } catch {
            // Telemetry code must NEVER throw. Path-validation exceptions like PathTooLongException,
            // NotSupportedException, or ArgumentException are theoretically reachable from a
            // pathological KCAP_CONFIG_DIR. This catch is defence-in-depth; triggering a delete
            // failure deterministically across platforms requires filesystem states a unit test
            // can't reliably create (exclusive locks), so this is not unit-tested. The constraint
            // is absolute: a failed delete means duplicates on the next drain, not lost events.
        }
    }

    string UnreachablePath => path + ".unreachable";

    /// <summary>When a send last failed to reach the host, for every kcap process sharing the spool.</summary>
    public DateTimeOffset? UnreachableSince() {
        try {
            return File.Exists(UnreachablePath)
                && DateTimeOffset.TryParse(File.ReadAllText(UnreachablePath), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                ? at
                : null;
        } catch {
            return null;
        }
    }

    public void MarkUnreachable(DateTimeOffset at) {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Replaced whole, so a concurrent UnreachableSince never reads a truncated marker as no marker.
            AtomicFile.Replace(UnreachablePath, at.ToString("o", CultureInfo.InvariantCulture));
        } catch { /* ignored */ }
    }

    public void ClearUnreachable() {
        try {
            if (File.Exists(UnreachablePath)) File.Delete(UnreachablePath);
        } catch { /* ignored */ }
    }

    void Trim() {
        try {
            var lines = File.ReadAllLines(path);
            if (lines.Length <= maxEvents) return;

            File.WriteAllLines(path, lines[^maxEvents..]);
        } catch {
            // Telemetry code must NEVER throw. Trim is best-effort; if it fails, the spool
            // grows slightly but the command proceeds. Enumerated filters have missed cases twice
            // already in this namespace — catch broadly.
        }
    }

    /// <summary>
    /// One parked event, as one line, stamped <c>opt_outs</c>.
    /// <para>The join key is removed here, and this is the only place it can be: the spool writes
    /// properties verbatim, so an undeliverable event would otherwise park a value that is supposed
    /// to live in memory for one auth run and nowhere else. Delivery fails on a blocked, offline or
    /// slow network — precisely when nobody is watching — and the file survives until a later send
    /// succeeds.</para>
    /// <para>Removed from a clone, never from the caller's object: the same event instance is still
    /// held by the in-memory queue, and mutating it would drop the key from a report still awaiting
    /// delivery. The property is dropped rather than replaced with a placeholder because unlike the
    /// debug renderer, whose reader wants to know whether the key was attached, a replayed event has
    /// no use for a value it cannot correlate with.</para>
    /// </summary>
    static string Serialize(TelemetryEvent e, int optOuts) {
        var properties = e.Properties.DeepClone().AsObject();
        properties.Remove(SetupJoin.PropertyName);

        return new JsonObject {
            ["event"]      = e.Name,
            ["properties"] = properties,
            ["timestamp"]  = e.Timestamp.ToString("o"),
            ["opt_outs"]   = optOuts,
        }.ToJsonString();
    }

    static TelemetryEvent? Deserialize(string line, int optOuts) {
        try {
            if (JsonNode.Parse(line) is not JsonObject o || o["opt_outs"]?.GetValue<int>() != optOuts) return null;
            var name = o["event"]?.GetValue<string>();
            var ts   = o["timestamp"]?.GetValue<string>();
            if (name is null || ts is null || o["properties"] is not JsonObject props) return null;

            return new TelemetryEvent(name, (JsonObject)props.DeepClone(), DateTimeOffset.Parse(ts, CultureInfo.InvariantCulture, DateTimeStyles.None));
        } catch (Exception) {
            // Broad catch required by the never-throw constraint: a torn write, truncated file,
            // or hand-edited spool can produce structurally-valid JSON with unexpected types,
            // which JsonNode.GetValue<T>() raises InvalidOperationException for. Any exception
            // escaping to the NativeAOT runtime causes SIGABRT. Graceful degradation is required.
            return null;
        }
    }
}
