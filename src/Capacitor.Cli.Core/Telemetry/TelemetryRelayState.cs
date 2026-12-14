using System.Text.Json;
using Capacitor.Cli.Core.Auth;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Best-effort persistence for relay anonymous-id linking and older-server backoff. Never throws.</summary>
public sealed class TelemetryRelayState(string path) {
    const string FileName = "telemetry-relay.json";

    public static readonly TimeSpan UnsupportedTtl = TimeSpan.FromHours(6);

    public static TelemetryRelayState For(ConfigRoot config) => new(config.Path(FileName));

    public bool IsLinked(string serverUrl, string deviceId) {
        var key = Key(serverUrl);
        return Read().LinkedDevices?.TryGetValue(key, out var saved) == true
            && string.Equals(saved, deviceId, StringComparison.Ordinal);
    }

    public void MarkLinked(string serverUrl, string deviceId) {
        var key   = Key(serverUrl);
        var state = Read();
        var linked = state.LinkedDevices is { } existing
            ? new Dictionary<string, string>(existing, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (linked.TryGetValue(key, out var saved) && string.Equals(saved, deviceId, StringComparison.Ordinal)) return;

        linked[key] = deviceId;
        Write(state with { LinkedDevices = linked });
    }

    public bool IsUnsupported(string serverUrl, DateTimeOffset now) {
        var key = Key(serverUrl);
        return Read().UnsupportedUntil?.TryGetValue(key, out var until) == true && now < until;
    }

    public void MarkUnsupported(string serverUrl, DateTimeOffset until) {
        var key   = Key(serverUrl);
        var state = Read();
        var map   = state.UnsupportedUntil is { } existing
            ? new Dictionary<string, DateTimeOffset>(existing, StringComparer.Ordinal)
            : new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        map[key] = until;
        Write(state with { UnsupportedUntil = map });
    }

    static string Key(string serverUrl) => ServerIdentity.Canonicalize(serverUrl) ?? serverUrl.Trim().TrimEnd('/').ToLowerInvariant();

    TelemetryRelayStateFile Read() {
        try {
            if (!File.Exists(path)) return new TelemetryRelayStateFile();
            return JsonSerializer.Deserialize(File.ReadAllText(path), CapacitorJsonContext.Default.TelemetryRelayStateFile)
                ?? new TelemetryRelayStateFile();
        } catch {
            return new TelemetryRelayStateFile();
        }
    }

    void Write(TelemetryRelayStateFile state) {
        var dir      = Path.GetDirectoryName(path) ?? "";
        var tempPath = Path.Combine(dir, $".{Path.GetFileName(path)}.tmp-{Guid.NewGuid():N}");
        try {
            Directory.CreateDirectory(dir);
            File.WriteAllText(tempPath, JsonSerializer.Serialize(state, CapacitorJsonContext.Default.TelemetryRelayStateFile));
            File.Move(tempPath, path, overwrite: true);
        } catch {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignored */ }
        }
    }
}
