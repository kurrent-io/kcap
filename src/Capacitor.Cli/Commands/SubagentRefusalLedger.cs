using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Skills;

namespace Capacitor.Cli.Commands;

/// <summary>
/// Per-server count of the imports in which the server refused a subagent's lines as unparsable. A strict resume
/// cannot finish its parent past a refused subagent, and a refusal the server repeats would hold the session
/// unfinished on every import. After <see cref="Limit"/> refusals the subagent is given up on and the parent finishes.
/// A transport failure or a retryable answer is never counted.
/// </summary>
internal sealed class SubagentRefusalLedger {
    internal const string FileName = "subagent-refusals.json";

    /// <summary>The refusals, across imports, after which a subagent is given up on.</summary>
    internal const int Limit = 3;

    readonly ConfigRoot                                       _config;
    readonly Dictionary<string, Dictionary<string, int>>      _counts;
    readonly Dictionary<(string Server, string Key), int?>    _changed = [];
    readonly Lock                                             _gate    = new();

    SubagentRefusalLedger(ConfigRoot config, Dictionary<string, Dictionary<string, int>> counts) {
        _config = config;
        _counts = counts;
    }

    public static SubagentRefusalLedger Load(ConfigRoot config) => new(config, Read(config, out _) ?? Empty());

    /// <summary>Counts one more refusal of <paramref name="agentId"/>'s lines; true once it reaches <see cref="Limit"/>.</summary>
    public bool Refused(string server, string sessionId, string agentId) {
        var key = Key(sessionId, agentId);

        lock (_gate) {
            if (!_counts.TryGetValue(server, out var sessions)) _counts[server] = sessions = new(StringComparer.Ordinal);
            var count = sessions[key] = sessions.GetValueOrDefault(key) + 1;
            _changed[(server, key)] = count;

            return count >= Limit;
        }
    }

    /// <summary>Drops the session's counts once it has finished, so a later resume starts from none.</summary>
    public void Forget(string server, string sessionId) {
        var prefix = Key(sessionId, "");

        lock (_gate) {
            if (!_counts.TryGetValue(server, out var sessions)) return;

            foreach (var key in sessions.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) {
                sessions.Remove(key);
                _changed[(server, key)] = null;
            }
        }
    }

    /// <summary>Merges this run's changes into the file. Best effort: a lost count only costs another attempt.</summary>
    public void Save() {
        lock (_gate) {
            if (_changed.Count == 0) return;

            try {
                using (_config.AcquireLock(FileName)) {
                    var onDisk = Read(_config, out var unreadable) ?? (unreadable ? null : Empty());
                    if (onDisk is null) return;

                    foreach (var ((server, key), count) in _changed) {
                        if (!onDisk.TryGetValue(server, out var sessions)) onDisk[server] = sessions = new(StringComparer.Ordinal);
                        if (count is { } n) sessions[key] = n;
                        else sessions.Remove(key);
                        if (sessions.Count == 0) onDisk.Remove(server);
                    }

                    Directory.CreateDirectory(_config.Directory);
                    AtomicFile.Replace(_config.Path(FileName), JsonSerializer.Serialize(onDisk, SubagentRefusalLedgerJsonContext.Default.DictionaryStringDictionaryStringInt32));
                }

                _changed.Clear();
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or AbandonedMutexException) { }
        }
    }

    static string Key(string sessionId, string agentId) => $"{sessionId}/{agentId}";

    static Dictionary<string, Dictionary<string, int>> Empty() => new(StringComparer.Ordinal);

    static Dictionary<string, Dictionary<string, int>>? Read(ConfigRoot config, out bool unreadable) {
        unreadable = false;

        try {
            var counts = JsonSerializer.Deserialize(File.ReadAllText(config.Path(FileName)), SubagentRefusalLedgerJsonContext.Default.DictionaryStringDictionaryStringInt32);

            return counts?
                .Where(s => s.Value is not null)
                .ToDictionary(s => s.Key, s => new Dictionary<string, int>(s.Value, StringComparer.Ordinal), StringComparer.Ordinal);
        } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException) {
            return null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            unreadable = true;

            return null;
        }
    }
}

[JsonSerializable(typeof(Dictionary<string, Dictionary<string, int>>))]
internal partial class SubagentRefusalLedgerJsonContext : JsonSerializerContext;
