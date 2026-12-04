using System.Globalization;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Skills;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// One MCP server process's tool calls, counted per UTC day and tool, saved under
/// <c>telemetry-mcp/&lt;endpoint&gt;/&lt;day&gt;/</c> with the org and edition they were made under, for a later run
/// sending to the same endpoint to send once the day is over.
/// <para>Each save writes a new file holding only what was recorded since the last, so concurrent servers never share
/// a file and nothing is counted twice. A taker claims each file by renaming it before reading it, so two runs taking
/// the same day send each file once between them, and only one run takes at a time, so a day goes out as one event
/// per tool.</para>
/// </summary>
/// <param name="endpoint">The PostHog host the calls are for; only a run sending there takes them.</param>
public sealed class McpUsageLedger(
        ConfigRoot config, string server, IReadOnlySet<string> declaredTools, TimeProvider time,
        string endpoint = HostsSettings.DefaultTelemetry, string? org = null, TelemetryEdition edition = TelemetryEdition.None) {
    public const string DirectoryName = "telemetry-mcp";

    /// <summary>How long after a day ends it is taken: long enough for every running server to have saved its last
    /// calls, which would otherwise arrive as a second event for the day.</summary>
    public static readonly TimeSpan Grace = 2 * McpTelemetry.SaveEvery;

    const string DefaultEndpointName = "default";

    const string TakeLock = "telemetry-mcp.take";

    const string DayFormat = "yyyy-MM-dd";

    static readonly DurationBucket[] Buckets = Enum.GetValues<DurationBucket>();

    readonly Lock _gate = new();

    readonly string _server = McpServerTools.Servers.Contains(server) ? server : "other";

    Dictionary<(DateOnly Day, string Tool), Counts> _counts = [];

    DateOnly? _lastDay;

    // The opt-out count when the unsaved counts began, -1 when they began while off; null with nothing unsaved.
    int? _optOutsAtStart;

    public void Record(string tool, bool ok, TimeSpan duration) {
        try {
            var day = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            var key = (day, declaredTools.Contains(tool) ? tool : "other");
            bool newDay;

            lock (_gate) {
                // Counting that begins while usage data is off is marked to drop: it may outlast the opt-out's own count.
                if (_counts.Count == 0)
                    _optOutsAtStart = TelemetryState.TryRead(config) is { Enabled: not false, OptOuts: { } count } ? count : -1;
                if (!_counts.TryGetValue(key, out var counts)) _counts[key] = counts = new Counts();
                counts.Add(ok, DurationBuckets.From(duration));
                newDay   = _lastDay is { } last && last != day;
                _lastDay = day;
            }

            if (newDay) Save();
        } catch { /* ignored */ }
    }

    /// <summary>Writes what was recorded since the last save, one file per day, stamped with the opt-out count it was
    /// recorded under. Drops it when the device has opted out, or opted out at any point since the counting began:
    /// none of it may be sent.</summary>
    public void Save() {
        try {
            Dictionary<(DateOnly Day, string Tool), Counts> taken;
            int? optOutsAtStart;
            lock (_gate) {
                if (_counts.Count == 0) return;
                (taken, _counts)                  = (_counts, []);
                (optOutsAtStart, _optOutsAtStart) = (_optOutsAtStart, null);
            }

            if (TelemetryState.TryRead(config) is not { Enabled: not false, OptOuts: { } optOuts } || optOuts != optOutsAtStart) return;

            foreach (var day in taken.GroupBy(c => c.Key.Day)) {
                var tools = new JsonObject();
                foreach (var ((_, tool), counts) in day) tools[tool] = counts.ToJson();

                var file = Path.Combine(EndpointDirectory(config, endpoint), day.Key.ToString(DayFormat, CultureInfo.InvariantCulture),
                                        $"{_server}-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
                var json = new JsonObject {
                    ["server"] = _server, ["org"] = org, ["edition"] = edition.Wire(), ["opt_outs"] = optOuts, ["tools"] = tools,
                }.ToJsonString();

                // A second try, for a taker that removed the day's directory between the two steps.
                for (var attempt = 0; attempt < 2; attempt++) {
                    try {
                        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                        AtomicFile.Replace(file, json);
                        break;
                    } catch { /* ignored */ }
                }

                // An opt-out saved after the check above may have cleared the ledger before this write landed.
                if (TelemetryState.TryRead(config) is { } after && (after.Enabled == false || after.OptOuts != optOuts))
                    try { File.Delete(file); } catch { /* ignored */ }
            }
        } catch { /* ignored */ }
    }

    /// <summary>Takes every day saved for <paramref name="endpoint"/> that ended at least <see cref="Grace"/> before
    /// <paramref name="now"/>: one rollup per day, org, edition, server and tool, with the files deleted. A file that
    /// cannot be read, or was recorded before an opt-out it outlived, is deleted and skipped. Nothing while another
    /// run is taking.</summary>
    public static IReadOnlyList<McpUsageRollup> TakeDue(ConfigRoot config, string endpoint, DateTimeOffset now) {
        var totals = new Dictionary<(DateOnly Day, string? Org, TelemetryEdition Edition, string Server, string Tool), Counts>();

        try {
            using var taking = config.AcquireLock(TakeLock, TimeSpan.Zero);
            if (TelemetryState.TryRead(config) is not { OptOuts: { } optOuts }) return [];

            var root = EndpointDirectory(config, endpoint);
            if (!Directory.Exists(root)) return [];

            foreach (var dir in Directory.EnumerateDirectories(root)) {
                if (!DateOnly.TryParseExact(Path.GetFileName(dir), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                 || new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) + Grace > now) continue;

                // Left by a taker or a writer killed mid-step: a live one finishes well inside the grace period.
                foreach (var pattern in (string[])["*.taking", "*.tmp"])
                foreach (var debris in Directory.EnumerateFiles(dir, pattern)) {
                    try {
                        if (LeftAt(debris) < now - Grace) File.Delete(debris);
                    } catch { /* ignored */ }
                }

                foreach (var file in Directory.EnumerateFiles(dir, "*.json")) {
                    if (Claim(file, now) is not { } claimed) continue;

                    try {
                        if (Read(claimed) is not { } read || read.OptOuts != optOuts) continue;

                        foreach (var (tool, counts) in read.Tools) {
                            var key = (day, read.Org, read.Edition, read.Server, tool);
                            if (!totals.TryGetValue(key, out var total)) totals[key] = total = new Counts();
                            total.Add(counts);
                        }
                    } finally {
                        try { File.Delete(claimed); } catch { /* ignored */ }
                    }
                }

                // Fails while another process still writes into the day, which leaves it for a later run.
                try { Directory.Delete(dir); } catch { /* ignored */ }
            }
        } catch { /* ignored */ }

        return [
            .. totals.OrderBy(t => t.Key.Day).ThenBy(t => t.Key.Org, StringComparer.Ordinal).ThenBy(t => t.Key.Edition)
                     .ThenBy(t => t.Key.Server, StringComparer.Ordinal).ThenBy(t => t.Key.Tool, StringComparer.Ordinal)
                     .Select(t => new McpUsageRollup(
                         new McpToolsDailyEvent(
                             t.Key.Day, t.Key.Server, t.Key.Tool, Capped(t.Value.Calls), Capped(t.Value.Errors), t.Value.Median()),
                         t.Key.Org, t.Key.Edition)),
        ];
    }

    static string EndpointDirectory(ConfigRoot config, string endpoint) =>
        config.Path(DirectoryName, TelemetrySpool.EndpointHash(endpoint) ?? DefaultEndpointName);

    /// <summary>Renames the file out of every other taker's view, naming when; null when another got there first.</summary>
    /// <remarks>The claim's time is in its name because a rename keeps the file's old write time.</remarks>
    internal static string? Claim(string file, DateTimeOffset now) {
        var claimed = $"{file}.{now.UtcTicks}.{Guid.NewGuid():N}.taking";
        try {
            File.Move(file, claimed);
            return claimed;
        } catch {
            return null;
        }
    }

    /// <summary>When a claim was made, from its name; otherwise, as for a partial write or a claim named without its
    /// time, the file's last write.</summary>
    static DateTimeOffset LeftAt(string file) {
        var parts = Path.GetFileName(file).Split('.');
        return file.EndsWith(".taking", StringComparison.Ordinal) && parts.Length >= 4
            && long.TryParse(parts[^3], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
    }

    static (string Server, string? Org, TelemetryEdition Edition, int OptOuts, List<(string Tool, Counts Counts)> Tools)? Read(string file) {
        try {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject o
             || o["server"]?.GetValue<string>() is not { } fileServer
             || TelemetryEditions.FromWire(o["edition"]?.GetValue<string>()) is not { } fileEdition
             || o["opt_outs"]?.GetValue<int>() is not { } optOuts
             || o["tools"] is not JsonObject tools) return null;

            var read = new List<(string, Counts)>();
            foreach (var (tool, node) in tools) {
                if (node is not JsonObject counts || Counts.FromJson(counts) is not { } parsed) return null;
                read.Add((tool, parsed));
            }
            return (fileServer, o["org"]?.GetValue<string>(), fileEdition, optOuts, read);
        } catch {
            return null;
        }
    }

    static int Capped(long count) => (int)Math.Min(count, McpToolsDailyEvent.MaxCount);

    sealed class Counts {
        readonly long[] _buckets = new long[Buckets.Length];

        public long Calls { get; private set; }

        public long Errors { get; private set; }

        public void Add(bool ok, DurationBucket bucket) {
            Calls++;
            if (!ok) Errors++;
            _buckets[(int)bucket]++;
        }

        public void Add(Counts other) {
            Calls  += other.Calls;
            Errors += other.Errors;
            for (var i = 0; i < _buckets.Length; i++) _buckets[i] += other._buckets[i];
        }

        public DurationBucket Median() {
            var middle = (_buckets.Sum() - 1) / 2;
            long seen  = 0;
            for (var i = 0; i < _buckets.Length; i++) {
                seen += _buckets[i];
                if (seen > middle) return Buckets[i];
            }
            return DurationBucket.UnderOneSecond;
        }

        public JsonObject ToJson() {
            var buckets = new JsonObject();
            for (var i = 0; i < _buckets.Length; i++)
                if (_buckets[i] > 0) buckets[Buckets[i].Wire()] = _buckets[i];

            return new JsonObject { ["calls"] = Calls, ["errors"] = Errors, ["buckets"] = buckets };
        }

        public static Counts? FromJson(JsonObject o) {
            var counts = new Counts {
                Calls  = o["calls"]?.GetValue<long>() ?? -1,
                Errors = o["errors"]?.GetValue<long>() ?? -1,
            };
            if (counts.Calls < 0 || counts.Errors < 0 || counts.Errors > counts.Calls || o["buckets"] is not JsonObject buckets) return null;

            foreach (var (wire, node) in buckets) {
                var index = Array.FindIndex(Buckets, b => b.Wire() == wire);
                var n     = node?.GetValue<long>() ?? -1;
                if (index < 0 || n < 0) return null;
                counts._buckets[index] = n;
            }
            return counts._buckets.Sum() == counts.Calls ? counts : null;
        }
    }
}
